using System.Formats.Tar;
using System.IO.Compression;

internal sealed partial class Qualification
{
    private sealed record Layout(string[] files, string[] managed, string[] core, int outputs,
        string[] arguments, Dictionary<string, string> env);

    private static Layout Describe(string root, string[]? packs = null, string[]? aot = null, bool split = false,
        string version = "", string[]? files = null, string[]? directories = null, bool managed = false,
        bool tools = false, string[]? lean = null)
    {
        var request = new
        {
            packs = packs ?? [], native_aot = aot ?? [], split_frameworks = split, sdk_version = version, sdk_files = files,
            sdk_directories = directories, managed_only = managed, keep_dotnet_tools = tools, lean = lean ?? []
        };
        var result = new Qualification().Run(Rules, [Combine(Here, "test_sdk_pack_layout.py"), root, Literal(request)], executable: Python);
        var response = JsonNode.Parse(result.Output)!;
        if (response["error"] != null) throw new InvalidDataException("Invalid SDK layout " + response["error"]);
        return response.Deserialize<Layout>()!;
    }

    // Exercise the actual gzip extraction command with exactly the environment the action declares.
    private static void Extract(string artifacts, string root, Layout layout, IEnumerable<string> entries, bool success = true,
        string? link = null, string? target = null, string? error = null)
    {
        Directory.CreateDirectory(root);
        using (var file = File.Create(Combine(root, "sdk.tar.gz")))
        using (var stream = new GZipStream(file, CompressionLevel.Fastest))
        using (var tar = new TarWriter(stream))
        {
            foreach (var name in entries)
            {
                using var data = new MemoryStream("payload"u8.ToArray());
                if (name.EndsWith('/'))
                    tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, name) { Mode = (UnixFileMode)493 });
                else if (name == link)
                    tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, name) { LinkName = target! });
                else
                    tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = data });
            }
        }
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true, UseShellExecute = false
        };
        start.Environment.Clear();
        foreach (var (key, value) in layout.env) start.Environment[key] = value;
        start.ArgumentList.Add(artifacts);
        foreach (var arg in layout.arguments) start.ArgumentList.Add(arg);
        var result = Execute(start, 60);
        Require((result.Status == 0) == success && (error == null || result.Errors.Contains(error)), root + "\n" + result.Log);
    }

    private static void TestLayouts(string root)
    {
        const string sdk = "sdk/11.0.100/";
        string[] tools = ["DotnetTools", "FSharp", "Roslyn"];
        string[] framework = ["shared/Microsoft.NETCore.App", "shared/Microsoft.AspNetCore.App"];
        string Work() => Combine(root, GetRandomFileName());

        var artifacts = Env("RULES_MSBUILD_ARTIFACTTOOLS", "");
        if (artifacts.Length == 0)
        {
            // Standalone self-test uses the same SDK as the qualification driver.
            var output = Work();
            new Qualification().Run(Rules, ["build", "tools/ArtifactTools/ArtifactTools.csproj", "--artifacts-path",
                output, "-c", "Release", "-o", Combine(output, "app"), "-p:UseSharedCompilation=false", "-p:NuGetAudit=false"],
                executable: Environment.ProcessPath!);
            artifacts = Combine(output, "app/ArtifactTools.dll");
        }
        Require(Describe(root).files.Contains("packs"), "Default pack tree");
        var packs = Describe(root, ["Ref", "Runtime", "NativeAOT", "ILCompiler"], ["NativeAOT", "ILCompiler"]);
        Require(packs.files.Except(packs.managed).ToHashSet().SetEquals(["packs/NativeAOT", "packs/ILCompiler"]) &&
            packs.managed.Contains("packs/Ref") && packs.managed.Contains("packs/Runtime") && !packs.files.Contains("packs"), "Selective pack layout");
        var split = Describe(root, ["Ref", "NativeAOT"], ["NativeAOT"], true);
        Require(split.core.ToHashSet().SetEquals(["dotnet", "host", framework[0]]) && split.managed.Contains(framework[1]) &&
            !split.managed.Contains("packs/NativeAOT"), "Framework and pack selection");
        var compiler = Describe(root, ["Ref", "AOT"], ["AOT"], true, "11.0.100", [".version", "MSBuild.dll"], tools);
        string[] excluded = ["packs/AOT", sdk + "DotnetTools", sdk + "FSharp"];
        Require(compiler.files.Except(compiler.managed).ToHashSet().SetEquals(excluded) &&
            compiler.outputs == compiler.files.Distinct().Count() && compiler.managed.Contains(sdk + "MSBuild.dll") &&
            compiler.managed.Contains(sdk + "Roslyn"), "Shared SDK outputs");
        foreach (var file in compiler.files)
            Require(!compiler.files.Any(x => x.StartsWith(file + "/", StringComparison.Ordinal)), "Overlapping SDK trees " + file);

        foreach (var invalid in new[] { "../bad", "two names", "wild*", "wild?", "wild[set]", "tab\tname" })
            Reject(() => Describe(root, [invalid]), "Invalid SDK layout");
        Reject(() => Describe(root, ["Ref", "Ref"]), "Invalid SDK layout");
        Reject(() => Describe(root, ["Ref"], ["missing"]), "Invalid SDK layout");
        Reject(() => Describe(root, managed: true), "pinned SDK inventory");
        (string Version, string[] Files, string[] Dirs)[] bad = [
            ("", ["file"], []), ("11.0.100", [], []), ("../11", [], tools), ("11.0.100", ["bad/name"], tools),
            ("11.0.100", ["FSharp"], tools), ("11.0.100", [], ["DotnetTools"])
        ];
        foreach (var (version, files, directories) in bad)
            Reject(() => Describe(root, version: version, files: files, directories: directories), "Invalid SDK layout");

        foreach (var mutation in new[] { "valid", "case", "missing", "extra", "hidden", "hidden-file" })
        {
            var work = Work();
            List<string> paths = ["packs/Ref/payload"];
            if (mutation != "missing") paths.Add(mutation == "case" ? "packs/ilcompiler/payload" : "packs/ILCompiler/payload");
            if (mutation == "extra") paths.Add("packs/NewPack/payload");
            if (mutation == "hidden") paths.Add("packs/.hidden/payload");
            if (mutation == "hidden-file") paths.Add("packs/.hidden");
            Extract(artifacts, work, Describe(work, ["Ref", "ILCompiler"], ["ILCompiler"]), paths, mutation == "valid");
            Require(File.ReadAllText(Combine(work, "layout/packs/Ref/payload")) == "payload", "Missing reference pack");
            if (mutation == "missing")
            {
                var full = Combine(work, "full");
                Extract(artifacts, full, Describe(full), paths);
            }
        }
        foreach (var extra in new[] { "", "shared/.hidden", "shared/.hidden/payload" })
        {
            var work = Work();
            var paths = framework.Select(x => x + "/payload").ToList();
            if (extra != "") paths.Add(extra);
            Extract(artifacts, work, Describe(work, split: true), paths, extra == "");
        }
        foreach (var (prefix, missing) in new[] { ("", false), ("./", false), ("./", true) })
        {
            var work = Work();
            var action = Describe(work, ["Ref", "AOT"], ["AOT"], true, "11.0.100", ["MSBuild.dll"], tools, managed: true);
            string[] kept = ["packs/Ref", sdk + "Roslyn", .. framework];
            List<string> paths = [prefix + sdk + "MSBuild.dll"];
            foreach (var directory in kept.Concat(excluded))
                if (!missing || directory != "packs/AOT") paths.AddRange([prefix + directory + "/", prefix + directory + "/nested/payload"]);
            Extract(artifacts, work, action, paths, !missing);
            if (missing) continue;
            foreach (var directory in kept) Require(File.Exists(Combine(work, "layout", directory, "nested/payload")), directory);
            foreach (var directory in excluded) Require(!Directory.EnumerateFileSystemEntries(Combine(work, "layout", directory)).Any(), directory);
        }
        foreach (var broken in new[] { false, true })
        {
            var work = Work();
            var layout = Describe(work, broken ? ["Ref"] : [], [], broken, "11.0.100", [], tools, true, true, broken ? ["task.dll"] : []);
            const string roslyn = sdk + "Roslyn/task.dll";
            List<string> paths = [sdk + "FSharp/", sdk + "FSharp/payload", sdk + "DotnetTools/", sdk + "DotnetTools/dotnet-format/task.dll", roslyn];
            if (broken) paths.AddRange([framework[0] + "/", framework[1] + "/", "packs/Ref/"]);
            Extract(artifacts, work, layout, paths, !broken, roslyn, "../DotnetTools/dotnet-format/task.dll", broken ? "Broken SDK link" : null);
            if (!broken)
                Require(layout.managed.Contains(sdk + "DotnetTools") && File.Exists(Combine(work, "layout", roslyn)) &&
                    !File.Exists(Combine(work, "layout", sdk, "FSharp/payload")), "Roslyn links into dotnet-format");
        }
        foreach (var mutation in new[] { "valid", "missing", "extra", "version", "file-directory", "directory-file", "symlink" })
        {
            var work = Work();
            var layout = Describe(work, version: "11.0.100", files: ["MSBuild.dll", ".version"], directories: tools);
            List<string> paths = [sdk + "MSBuild.dll", sdk + ".version", .. tools.Select(x => sdk + x + "/payload")];
            if (mutation == "missing") paths.RemoveAt(0);
            if (mutation == "extra") paths.Add(sdk + ".hidden");
            if (mutation == "version") paths.Add("sdk/12.0.100/payload");
            if (mutation == "file-directory") paths[0] += "/payload";
            if (mutation == "directory-file") paths[2] = sdk + "DotnetTools";
            Extract(artifacts, work, layout, paths, mutation == "valid", mutation == "symlink" ? paths[0] : null, ".version");
            if (mutation == "valid")
                foreach (var tool in tools) Require(File.ReadAllText(Combine(work, "layout", sdk, tool, "payload")) == "payload", tool);
        }
    }
}
