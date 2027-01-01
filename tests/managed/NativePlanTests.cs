using System.Text.Json.Nodes;
using RulesMSBuild.SourceTools;

public sealed class NativePlanTests : ToolFixture
{
    private string At(string name) => NativePlan.Canonical(PathOf(name));
    private string FileAt(string name, string content = "input") { Write(name, content); return At(name); }
    private static string Quote(string word) => "'" + word.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    [Theory]
    [InlineData("native-plan")]
    [InlineData("coreclr-plan")]
    public void CommandsAreRegisteredAndRejectUnknownModes(string command) =>
        DotnetRun([SourceRunner, command, "typo"], Root).Reject("Unknown native plan mode");

    [Theory]
    [InlineData("clang 'a b' \"c d\" e\\ f ''", new[] { "clang", "a b", "c d", "e f", "" })]
    [InlineData("clang a\\\nb \'c\\d\' \"e\\q\"", new[] { "clang", "ab", "c\\d", "e\\q" })]
    public void SplitsEvaluatedShellWords(string text, string[] expected) => Assert.Equal(expected, NativePlan.Words(text));

    [Theory]
    [InlineData("'unterminated")]
    [InlineData("trailing\\")]
    public void RejectsMalformedWords(string text) => Assert.Throws<InvalidDataException>(() => NativePlan.Words(text));

    [Fact]
    public void FailedDependencyQueryReportsCapturedOutput()
    {
        if (OperatingSystem.IsWindows()) return;
        Write("clang.sh", "echo 'missing header'\nexit 7\n");
        var failure = Assert.Throws<IOException>(() => new NativePlan().Dependencies(["/bin/sh", "clang.sh"], Root));
        Assert.Contains("exited with 7", failure.Message);
        Assert.Contains("missing header", failure.Message);
    }

    [Fact]
    public void UnknownModesAreRejectedBeforeReadingInputs()
    {
        Assert.Throws<ArgumentException>(() => NativePlan.Dispatch(false, ["typo"]));
        Assert.Throws<ArgumentException>(() => NativePlan.Dispatch(true, ["typo"]));
    }

    private (string Source, string Cwd, string[] Commands) SystemFixture()
    {
        var source = At("source");
        var cwd = At("source/build");
        foreach (var name in new[] { "build/Common/config.h", SystemNativePlan.Selected,
            "src/runtime/src/native/libs/helper.c", "src/runtime/src/native/libs/verify-entrypoints.sh",
            "src/runtime/src/native/libs/System.Native/entrypoints.c" }) FileAt("source/" + name, Path.GetFileName(name));
        var helper = At("source/src/runtime/src/native/libs/helper.c");
        var selected = At("source/" + SystemNativePlan.Selected);
        return (source, cwd,
        [
            $"clang -MD -MT min/helper.c.o -MF deps -o min/helper.c.o -c {Quote(helper)}",
            $"clang -DSHARED -I{Quote(cwd)}/Common -o so/pal_time.c.o -c {Quote(selected)}",
            $"clang -DSTATIC -o archive/pal_time.c.o -c {Quote(selected)}",
            ": && ar qc minipal/libminipal.a min/helper.c.o && ranlib minipal/libminipal.a && :",
            $": && clang -shared -o System.Native/libSystem.Native.so so/pal_time.c.o minipal/libminipal.a && cd {Quote(cwd)}/System.Native && {Quote(source)}/src/runtime/src/native/libs/verify-entrypoints.sh",
            ": && ar qc System.Native/libSystem.Native.a archive/pal_time.c.o && :",
        ]);
    }

    [Fact]
    public void SystemNativeProjectsClosuresAndReplaysCompileAndOrderedLink()
    {
        var (source, cwd, commands) = SystemFixture();
        var driver = new NativePlan((args, work) =>
        {
            Assert.Equal(cwd, work);
            if (args[0] == "ninja") { Assert.Equal(["ninja", "-t", "commands", "System.Native", "System.Native-Static"], args); return string.Join('\n', commands); }
            Assert.Equal(["-MM", "-MT", "unit"], args[^3..]);
            foreach (var flag in new[] { "-o", "-MF", "-MD", "-c" }) Assert.DoesNotContain(flag, args);
            return "unit: " + Quote(args[^4]) + (args.Contains("-DSHARED") ? " \\\n Common/config.h" : "");
        });
        new SystemNativePlan(driver).Project(source, cwd, At("plan"));
        Assert.Equal("helper.c", Read("plan/common/minipal/helper.c.o/source.c"));
        Assert.Equal("config.h", Read("plan/selected/shared/pal_time.c.o/files/build/Common/config.h"));
        Assert.False(Directory.Exists(At("plan/selected/static/pal_time.c.o/files")));
        foreach (var file in Directory.EnumerateFiles(At("plan"), "command.json", SearchOption.AllDirectories)) Assert.DoesNotContain(source, File.ReadAllText(file));
        Assert.Contains("-DSTATIC", NativePlan.Read(At("plan/selected/static/pal_time.c.o")).Args);

        var edited = FileAt("edit.c", "new implementation");
        var compile = new NativePlan((args, work) =>
        {
            Assert.Equal(At("sandbox/build"), work);
            Assert.Equal("config.h", File.ReadAllText(Path.Combine(work, "Common/config.h")));
            Assert.Equal("new implementation", File.ReadAllText(args[^1]));
            Assert.Contains("-I" + work + "/Common", args);
            File.WriteAllText(Path.Combine(work, NativePlan.Value(args, "-o")), "object");
            return "";
        });
        new SystemNativePlan(compile).Run(At("plan/selected/shared/pal_time.c.o"), At("objects/pal_time.c.o"), [edited], At("sandbox"));
        Assert.Equal("object", Read("objects/pal_time.c.o"));
        var archive = FileAt("libminipal.a", "helper");
        var links = 0;
        new SystemNativePlan(new NativePlan((args, work) =>
        {
            links++;
            if (args[0] == "clang")
            {
                Assert.Equal(["object", "helper"], args[^2..].Select(name => File.ReadAllText(Path.Combine(work, name))).ToArray());
                File.WriteAllText(Path.Combine(work, NativePlan.Value(args, "-o")), "linked");
            }
            else { Assert.EndsWith("System.Native", work); Assert.Equal("verify-entrypoints.sh", File.ReadAllText(args[0])); }
            return "";
        })).Run(At("plan/shared"), At("library.so"), [archive, At("objects")], At("link"));
        Assert.Equal(2, links);
        Assert.Equal("linked", Read("library.so"));
    }

    [Fact]
    public void SystemNativeScrubsLogicalAndCanonicalRoots()
    {
        if (OperatingSystem.IsWindows()) return;
        var (source, cwd, commands) = SystemFixture();
        var alias = PathOf("alias");
        Directory.CreateSymbolicLink(alias, source);
        commands[1] = commands[1].Replace(source, alias, StringComparison.Ordinal);
        new SystemNativePlan(new NativePlan((args, _) => args[0] == "ninja" ? string.Join('\n', commands) : "unit: " + Quote(args[^4])))
            .Project(alias, Path.Combine(alias, "build"), At("plan"));
        foreach (var file in Directory.EnumerateFiles(At("plan"), "command.json", SearchOption.AllDirectories)) Assert.DoesNotContain(Root, File.ReadAllText(file));
    }

    [Fact]
    public void UnexpectedSystemNativeEdgesFailClosed()
    {
        var (_, _, commands) = SystemFixture();
        foreach (var extra in new[] { commands[0], "ninja -t clean", "clang -shared -o other.so" })
            Assert.Throws<InvalidDataException>(() => SystemNativePlan.Commands([.. commands, extra]));
        Assert.Throws<InvalidDataException>(() => SystemNativePlan.Commands(commands[..^1]));
    }

    [Fact]
    public void CoreClrUsesFullObjectPathsAndPreservesRepeatedArchives()
    {
        const string library = "jit/libclrjit.so";
        string[] direct = ["a/config.cpp.o", "b/config.cpp.o"];
        string[] support = ["foo.a", "bar.a", "foo.a"];
        string[] commands = ["clang++ -o a/config.cpp.o -c /src/a/config.cpp", "clang++ -o b/config.cpp.o -c /src/b/config.cpp",
            "clang++ -o unrelated.o -c /src/support.cpp", ": && clang++ -shared -o " + library + " " + string.Join(' ', direct.Concat(support)) + " && :"];
        var (link, objects) = CoreClrPlan.Model(commands, library);
        Assert.Equal(direct, objects.Keys);
        Assert.Equal(support, link[^3..]);
        Assert.NotEqual(CoreClrPlan.Key(direct[0]), CoreClrPlan.Key(direct[1]));
        Assert.Throws<InvalidDataException>(() => CoreClrPlan.Model([.. commands, commands[0]], library));
        Assert.Throws<InvalidDataException>(() => CoreClrPlan.Model(commands[..^1], library));
        NativePlan.Write(At("plan"), new("build", library, link));
        foreach (var obj in direct.Reverse()) FileAt("objects/" + CoreClrPlan.Key(obj), obj);
        new CoreClrPlan(new NativePlan((args, cwd) =>
        {
            Assert.Equal(link, args);
            Assert.Equal(direct, args[^5..^3].Select(name => File.ReadAllText(Path.Combine(cwd, name))).ToArray());
            File.WriteAllText(Path.Combine(cwd, library), "linked");
            return "";
        })).Run("link", At("plan"), At("linked"), [At("objects")], At("stage"));
        Assert.Equal("linked", Read("linked"));
    }

    [Fact]
    public void CoreClrBuildsOnlyGeneratedPrerequisites()
    {
        var runs = new List<string[]>();
        new CoreClrPlan(new NativePlan((args, cwd) =>
        {
            Assert.Equal("obj", cwd);
            if (args is ["ninja", "-t", "targets", "all"]) return "lib.so: LINK\nall_units: phony\nunit.o: COMPILE\ngen: CUSTOM_COMMAND\ncommon.a: AR\nheader.pch: PCH\n";
            if (args is ["ninja", "-t", "query", "lib.so", "unit.o"]) return "lib.so:\n  input: LINK\n    unit.o\n    | common.a\n    || all_units\n  outputs:\n    other\nunit.o:\n  input: COMPILE\n    /src/unit.cpp\n    | header.pch\n    || gen\n  outputs:\n    lib.so\n";
            runs.Add(args); return "";
        })).Prepare("obj", "lib.so", ["unit.o"]);
        Assert.Equal(["ninja", "-j2", "common.a", "gen", "header.pch"], Assert.Single(runs));
    }

    [Fact]
    public void CoreClrCdacRequiresOnlyItsDataObject()
    {
        var runs = new List<string[]>();
        new CoreClrPlan(new NativePlan((args, _) =>
        {
            if (args is ["ninja", "-t", "targets", "all"]) return "lib.so: LINK\nheaders: phony\nvm/contract-descriptor.c: CUSTOM_COMMAND\ndata.o: CXX\nvm: phony\n";
            if (args is ["ninja", "-t", "commands", "-s", "vm/contract-descriptor.c"]) return "cd /obj && /sdk/dotnet /bin/cdac-build-tool.dll compose data.o";
            if (args is ["ninja", "-t", "query", "lib.so", "unit.o"]) return "lib.so:\n  input: LINK\n    unit.o\nunit.o:\n  input: CXX\n    || headers\n";
            if (args is ["ninja", "-t", "query", "headers"]) return "headers:\n  input: phony\n    || vm/contract-descriptor.c\n";
            if (args is ["ninja", "-t", "query", "vm/contract-descriptor.c"]) return "vm/contract-descriptor.c:\n  input: CUSTOM_COMMAND\n    data.o\n    || vm\n";
            runs.Add(args); return "";
        })).Prepare("obj", "lib.so", ["unit.o"]);
        Assert.Equal(2, runs.Count);
        Assert.Equal(["ninja", "-j2", "data.o"], runs[0]);
        Assert.Equal(["/sdk/dotnet", "/bin/cdac-build-tool.dll", "compose", "data.o"], runs[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CoreClrProjectsDirectPchOrUnityAndStagesSupportFiles(bool pch)
    {
        var root = At("source");
        var cwd = At("source/obj");
        var selected = FileAt("source/src/runtime/src/coreclr/vm/array.cpp", "array");
        var unity = FileAt("source/obj/unity.cpp", "#include \"" + root + "/helper.cpp\"");
        var header = FileAt("source/inc/header.h", "header");
        FileAt("source/obj/header.pch");
        FileAt("source/obj/common.a");
        FileAt("source/obj/exports.map");
        var pchFlags = pch ? " -include-pch " + Quote(cwd + "/header.pch") : "";
        var library = "vm/libcoreclr.so";
        new CoreClrPlan(new NativePlan((args, work) =>
        {
            Assert.Equal(cwd, work);
            if (args is ["ninja", "-t", "commands", _]) return $"clang++{pchFlags} -o selected.o -c {Quote(selected)}\nclang++{pchFlags} -o unity.o -c {Quote(unity)}\n: && clang++ -shared -o {library} selected.o unity.o common.a -Wl,--version-script=exports.map && :";
            if (args is ["ninja", "-t", "targets", "all"]) return "common.a: AR\nheader.pch: PCH\n";
            if (args is ["ninja", "-t", "query", ..]) return "vm/libcoreclr.so:\n  input: LINK\n    common.a\nselected.o:\n  input: CXX\n    header.pch\n";
            if (args is ["ninja", "-t", "deps", "header.pch"]) return "header.pch: #deps 2, deps mtime 1 (VALID)\n    " + header;
            if (args[0] == "tar") { File.WriteAllText(args[Array.IndexOf(args, "-cf") + 1], "packed"); return ""; }
            if (args[0] == "ninja") return "";
            return "unit: " + Quote(args[^4]) + " " + Quote(header);
        })).Project(root, cwd, library, "vm/array.cpp", At("plan"));
        Assert.Equal("input", Read("plan/link/files/obj/common.a"));
        Assert.Equal("input", Read("plan/link/files/obj/exports.map"));
        var commands = Directory.EnumerateFiles(At("plan"), "command.json", SearchOption.AllDirectories).ToArray();
        Assert.Equal(3, commands.Length);
        var selectedDirectory = Path.GetDirectoryName(Assert.Single(commands, path => path.Contains("/selected/", StringComparison.Ordinal)))!;
        var unityDirectory = Path.GetDirectoryName(Assert.Single(commands, path => path.Contains("/common/", StringComparison.Ordinal)))!;
        Assert.Equal("array", File.ReadAllText(Path.Combine(selectedDirectory, "source")));
        Assert.Equal(pch ? root : null, NativePlan.Read(selectedDirectory).VirtualRoot);
        Assert.Equal(root, NativePlan.Read(unityDirectory).VirtualRoot);
        Assert.Equal(pch ? 1 : 0, Directory.GetFiles(At("plan/pch")).Length);
        Assert.Equal(!pch, File.Exists(Path.Combine(selectedDirectory, "files/inc/header.h")));
        foreach (var command in commands)
        {
            var data = NativePlan.Read(Path.GetDirectoryName(command)!);
            Assert.All(data.Args, arg => Assert.DoesNotContain(root, arg));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void CoreClrVfsRewritesOutputsAndStagesAllIncludeDirectories(bool pch, bool direct)
    {
        var root = At("stage");
        var replacement = FileAt("edit.cpp", "replacement");
        var archive = FileAt("header.pch.tar");
        string[] includes = ["-I@VMR@/debug/debug-pal/../../pal/inc", "-I@VMR@/missing", "-I", "@VMR@/separate", "-isystem", "@VMR@/system-missing", "-isystem@VMR@/joined-system"];
        string[] pchFlags = !pch ? [] : direct ? ["-include-pch", "@VMR@/obj/header.pch"] : ["-Xclang", "-include-pch", "-Xclang", "@VMR@/obj/header.pch"];
        NativePlan.Write(At("plan"), new("obj", "@VMR@/obj/unit.o",
            ["clang++", .. includes, .. pchFlags, "-MD", "-MT", "@VMR@/obj/unit.o", "-MF", "@VMR@/obj/unit.d", "-o", "@VMR@/obj/unit.o", "-c", "@VMR@/unit.cpp"], "unit.cpp", "/configure"));
        new CoreClrPlan(new NativePlan((args, cwd) =>
        {
            if (args[0] == "tar") { Assert.Equal(["tar", "--no-same-owner", "-xf", archive, "-C", root], args); return ""; }
            Assert.Equal("replacement", File.ReadAllText(Path.Combine(root, "unit.cpp")));
            foreach (var path in new[] { "debug/debug-pal", "pal/inc", "missing", "separate", "system-missing", "joined-system" }) Assert.True(Directory.Exists(Path.Combine(root, path)), path);
            Assert.Contains("-I" + root + "/missing", args);
            Assert.Contains(root + "/separate", args);
            Assert.Contains(root + "/system-missing", args);
            Assert.Contains("-isystem" + root + "/joined-system", args);
            if (pch) Assert.Contains("/configure/obj/header.pch", args);
            Assert.DoesNotContain("-fno-validate-pch", args);
            foreach (var flag in new[] { "-MD", "-MT", "-MF" }) Assert.DoesNotContain(flag, args);
            Assert.Equal(Path.Combine(root, "obj/unit.o"), NativePlan.Value(args, "-o"));
            Assert.Equal(Path.Combine(root, "unit.cpp"), NativePlan.Value(args, "-c"));
            var overlay = JsonNode.Parse(File.ReadAllText(NativePlan.Value(args, "-ivfsoverlay")))!;
            Assert.Equal("/configure", overlay["roots"]![0]!["name"]!.GetValue<string>());
            Assert.Equal(root, overlay["roots"]![0]!["external-contents"]!.GetValue<string>());
            File.WriteAllText(NativePlan.Value(args, "-o"), "compiled");
            return "";
        })).Run("compile", At("plan"), At("unit.o"), pch ? [replacement, Path.GetRelativePath(Environment.CurrentDirectory, archive)] : [replacement], root);
        Assert.Equal("compiled", Read("unit.o"));
    }

    [Fact]
    public void PchArchivesHaveStableOwnerAndHeaderClosure()
    {
        var root = At("source");
        var cwd = At("source/obj");
        FileAt("source/obj/header.pch");
        FileAt("source/inc/header.h");
        new CoreClrPlan(new NativePlan((args, _) =>
        {
            if (args[0] == "ninja") return "header.pch: #deps 2, deps mtime 1 (VALID)\n    " + root + "/inc/header.h\n    /usr/include/stdio.h\n";
            Assert.Equal(["tar", "--mtime=@0", "--owner=0", "--group=0", "--numeric-owner", "-cf", At("pch.tar"), "-C", root, "inc/header.h", "obj/header.pch"], args);
            return "";
        })).PackPch(root, cwd, "header.pch", Path.GetRelativePath(Environment.CurrentDirectory, At("pch.tar")));
    }

    [Fact]
    public void StagingPreservesSharedLibraryExecutionAndNormalizesWritePermissions()
    {
        if (OperatingSystem.IsWindows()) return;
        var source = FileAt("lib.so");
        File.SetUnixFileMode(source, (UnixFileMode)0x1ff);
        NativePlan.Stage(source, At("copied/lib.so"));
        Assert.Equal((UnixFileMode)0x1ed, File.GetUnixFileMode(At("copied/lib.so")));
    }
}
