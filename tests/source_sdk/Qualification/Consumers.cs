using System.IO.Compression;
using System.Xml.Linq;

internal sealed partial class Qualification
{
    private void Scenarios(Options options)
    {
        var workspace = options.Value("workspace");
        var outputBase = options.Value("output-base");
        var batch = options.Flag("batch");
        var startup = options.Values("bazel-startup-option").ToList();
        var extra = options.Values("bazel-option").ToArray();
        var reuse = options.Flag("require-source-reuse");
        var expected = options.Value("runtime-version");
        int jobs = options.Positive("jobs") ?? 2, timeout = options.Positive("timeout") ?? 600;
        string root = options.Paths(1).Single();
        Directory.CreateDirectory(root);
        workspace = GetFullPath(workspace ?? Combine(root, "source"));
        Require(File.Exists(Combine(workspace, "BUILD.bazel")), "Prepare the source SDK workspace first");
        if (batch) startup.Add("--batch");
        startup.Add("--output_base=" + GetFullPath(outputBase ?? Combine(root, "base")));
        startup.Add("--ignore_all_rc_files");

        var contract = Combine(workspace, "app-contract.json");
        var sdk = (File.Exists(contract) ? Read(contract)["SdkVersion"] : Read(Combine(workspace, "global.json"))["sdk"]!["version"])!.ToString();
        var framework = "net" + sdk[..sdk.LastIndexOf('.')];
        var fixture = Combine(Here, "scenarios");
        var scenarios = Combine(workspace, "scenarios");
        Directory.CreateDirectory(Combine(scenarios, "Views"));
        foreach (var path in Directory.EnumerateFiles(fixture).Concat(Directory.EnumerateFiles(Combine(fixture, "Views"), "*.cshtml")))
        {
            var relative = GetRelativePath(fixture, path);
            var target = Combine(scenarios, relative == "BUILD.bazel.in" ? "BUILD.bazel" : relative);
            File.WriteAllText(target, File.ReadAllText(path).Replace("net11.0", framework).Replace("11.0.101", sdk));
        }

        List<object> reports = [];
        void Check(string name, string[] targets, string? marker = null)
        {
            var log = Combine(root, name + ".execution.json");
            string[] test = marker == null ? [] : ["--test_output=all", "--nocache_test_results"];
            var result = Run(workspace, [.. startup, marker == null ? "build" : "test", .. targets, "--jobs=" + jobs,
                "--lockfile_mode=off", "--execution_log_json_file=" + log, .. extra, .. test], Combine(root, name + ".log"), timeout);
            Require(marker == null || result.Log.Contains(marker), $"Missing {marker} in {name}.log");
            if (reuse)
                foreach (var action in Actions(log))
                    if (action.mnemonic is "SourceSdkBuild" or "SourceSdkArchive" or "SourceSdkAssemble" or "RuntimeNative" or "SourceRuntimePack"
                        or "SourcePackSdkLayout" || (action.mnemonic == "MSBuildLayout" && action.targetLabel is string label &&
                            (label.EndsWith(":Microsoft.NETCore.App.Host.linux-arm64", StringComparison.Ordinal) ||
                                label.EndsWith(":Microsoft.NETCore.App.Host.linux-x64", StringComparison.Ordinal)))
                        || action.mnemonic.StartsWith("SourceSdkComponent", StringComparison.Ordinal))
                        Require(action.cacheHit, $"{name} rebuilt {action.mnemonic} {action.targetLabel}");
            reports.Add(new { @case = name, exitCode = result.Status });
            Console.WriteLine($"{name} {result.Status}");
        }

        try
        {
            Check("package", ["//scenarios:package_test"], "SOURCE_SDK_PACKAGE=42");
            var app = Combine(scenarios, "PackageApp.cs");
            EditFile(app, "PackageValue.Get() + 0", "PackageValue.Get() + 1", all: true);
            Check("package-edit", ["//scenarios:package_test"], "SOURCE_SDK_PACKAGE=43");
            Check("razor", ["//scenarios:razor_test"], "<p>source SDK razor</p>");
            Check("publish", ["//scenarios:pack", "//scenarios:publish", "//scenarios:publish_host"]);

            var output = Combine(workspace, "bazel-bin/scenarios");
            var package = Combine(output, "pack/SourceSdk.Package.1.0.0.nupkg");
            using var archive = ZipFile.OpenRead(package);
            using var spec = archive.Entries.Single(e => e.FullName.EndsWith(".nuspec", StringComparison.Ordinal)).Open();
            var metadata = XDocument.Load(spec).Descendants().First(e => e.Name.LocalName == "metadata");
            string Property(string name) => metadata.Elements().Single(e => e.Name.LocalName == name).Value;
            string id = Property("id"), version = Property("version");
            using var dll = archive.GetEntry($"lib/{framework}/Package.dll")!.Open();
            Require(id == "SourceSdk.Package" && version == "1.0.0" && dll.ReadByte() == 'M' && dll.ReadByte() == 'Z', package);
            reports.Add(new { @case = "inspect-package", id, version, sha256 = Digest(package) });

            var host = Resolved(Combine(output, "publish_host"));
            var sdkRoot = GetDirectoryName(host)!;
            var result = Run(workspace, [Combine(output, "publish.layout/Publish.dll")], seconds: timeout, executable: host,
                environment: new() { ["DOTNET_ROOT"] = sdkRoot, ["DOTNET_MULTILEVEL_LOOKUP"] = "0" });
            var lines = result.Output.Trim().Split('\n', StringSplitOptions.TrimEntries);
            Require(lines.Length == 2 && lines[0] == "SOURCE_SDK_PUBLISH", result.Log);
            var identity = JsonNode.Parse(lines[1])!;
            var runtime = expected ?? Runtime(sdk);
            Require(identity["runtimeVersion"]!.ToString() == runtime, "Unexpected runtimeVersion");
            Require(Resolved(identity["processPath"]!.ToString()) == host, "Unexpected processPath");
            var core = Resolved(identity["coreLibraryPath"]!.ToString());
            Require(core.StartsWith(Combine(sdkRoot, "shared/Microsoft.NETCore.App", runtime) + "/", StringComparison.Ordinal),
                "Unexpected coreLibraryPath");
            identity["case"] = "execute-published-app";
            identity["output"] = lines[0];
            identity["sdkVersion"] = sdk;
            identity["targetFramework"] = framework;
            reports.Add(identity);
            Write(Combine(root, "scenarios-report.json"), reports);
        }
        finally
        {
            Run(workspace, [.. startup, "shutdown"], seconds: 120);
        }
    }

    // NuGet can use .NET Standard satellites for a net11.0 app when the
    // net11.0 package assets are missing. Check all three pinned VMR targets.
    private static void CheckFSharpCore(string package)
    {
        using var archive = ZipFile.OpenRead(package);
        string[] Satellites(string framework)
        {
            string prefix = $"lib/{framework}/";
            return archive.Entries.Where(entry => entry.Name == "FSharp.Core.resources.dll" &&
                    entry.FullName.StartsWith(prefix, StringComparison.Ordinal) && entry.Length > 0)
                .Select(entry => entry.FullName[prefix.Length..]).Order(StringComparer.Ordinal).ToArray();
        }

        var expected = Satellites("net11.0");
        Require(expected.Length > 0, "Missing FSharp.Core translations for net11.0");
        foreach (string framework in new[] { "netstandard2.0", "netstandard2.1" })
            Require(Satellites(framework).SequenceEqual(expected), $"FSharp.Core translations differ for {framework}");
    }

    private void Language(Options options, bool vb)
    {
        var cache = options.Value("cache-url") ?? "";
        bool split = options.Flag("split-fsharp");
        var root = options.Paths(1).Single();
        Fresh(root);
        var module = File.ReadAllText(Combine(Rules, "examples/source-sdk-app/MODULE.bazel"));
        if (split)
        {
            const string declaration = "dotnet_source.sdk(";
            Require(module.Contains(declaration), "Missing source SDK declaration");
            module = module.Replace(declaration, declaration + "\n    components = True,\n    split_fsharp = True,");
        }
        var workspace = Combine(root, vb ? "fixture" : "workspace");
        CopyWorkspace(vb ? Combine(Rules, "tests/integration/fixtures/visual_basic") : Combine(Here, "fsharp"), workspace);
        File.WriteAllText(Combine(workspace, "MODULE.bazel"),
            module.Replace("\"../..\"", JsonSerializer.Serialize(vb ? "../msbuild-bazel" : Rules)));
        void Edit(string name, string before, string after) => EditFile(Combine(workspace, name), before, after, all: true);

        var sync = Combine(root, "sync.execution.json");
        if (vb)
        {
            foreach (var project in new[] { "App/App.csproj", "Library/Library.vbproj" }) Edit(project, "net10.0", "net11.0");
            File.Copy(Combine(Rules, "global.json"), Combine(workspace, "global.json"), true);
            File.AppendAllText(Combine(workspace, "App/Program.cs"), "System.Console.WriteLine(\"VMR_RUNTIME=\" + System.Environment.Version);\n");
            // Run the same pinned Bazel and managed tools as the regular Visual Basic test.
            Run(Rules, ["test", "//tests/integration:visual_basic", "--nocache_test_results", "--test_output=errors",
                "--test_timeout=7200", "--test_env=SOURCE_SDK_VB_ROOT", "--test_env=SDK_CACHE_URL"],
                environment: new() { ["SOURCE_SDK_VB_ROOT"] = root, ["SDK_CACHE_URL"] = cache });
            CheckDirect(sync, cache != "", split);
            foreach (var (stage, value) in new[] { ("seed", 1), ("body", 2), ("independent-recovery", 2), ("recovered-edit", 3) })
            {
                var lines = File.ReadAllLines(Combine(root, stage + ".log"));
                Require(lines.Contains($"VB:{value}") && lines.Contains("VMR_RUNTIME=11.0.1"), stage);
            }
            CheckGraph(Combine(root, "independent-recovery.json"));
            Console.WriteLine("PASS VB edits, VMR runtime and fresh-base graph recovery");
            return;
        }

        Result Build(string label, string command, string target, string[]? flags = null, bool? success = true) =>
            Run(workspace, ["--batch", "--host_jvm_args=-Xmx1024m", "--output_base=" + Combine(root, label == "fresh-base" ? "fresh" : "base"),
                "--output_user_root=" + Combine(root, "user"), "--ignore_all_rc_files", command, target, "--jobs=2", "--remote_cache=" + cache,
                "--remote_upload_local_results=false", "--disk_cache=" + Combine(root, "disk-cache"), .. flags ?? []],
                Combine(root, label + ".log"), success: success);

        var build = Combine(workspace, "BUILD.bazel");
        File.Move(build + ".in", build);
        Build("sync", "run", "//:sync", ["--execution_log_json_file=" + sync]);
        CheckDirect(sync, cache != "", split);
        CheckFSharpCore(Directory.EnumerateFiles(Combine(workspace, "bazel-bin"), "FSharp.Core.*.nupkg").Single());
        File.AppendAllText(build, """
            load(":graph.generated.bzl", "app_graph")
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_test")
            app_graph(name="graph")
            msbuild_graph_test(name="smoke",graph=":graph",project="App/App.fsproj")
            """ + "\n");

        void Smoke(string name, int expected)
        {
            var log = Combine(root, name + ".execution.json");
            var result = Build(name, "test", "//:smoke", ["--test_output=all", "--nocache_test_results", "--execution_log_json_file=" + log]);
            Require(result.Lines.Contains("FSHARP_RESULT=" + expected) && Actions(log).Any(x => x.mnemonic == "TestRunner" && !x.cacheHit), name);
            if (name == "fresh-base") CheckGraph(log);
        }
        Smoke("seed", 42);
        Edit("Library/Arithmetic.fs", "n + 1", "n + 2");
        Smoke("inline-edit", 43);
        Smoke("fresh-base", 43);
        Build("sync-check", "run", "//:sync", ["--", "--check"]);
        const string signature = "    <Compile Include=\"Arithmetic.fsi\" />";
        const string implementation = "    <Compile Include=\"Arithmetic.fs\" />";
        Edit("Library/Library.fsproj", signature + "\n" + implementation, implementation + "\n" + signature);
        var failure = Build("reordered-sync", "run", "//:sync", success: null);
        if (failure.Status == 0) failure = Build("reordered-build", "build", "//:graph", success: false);
        Require(failure.Log.Contains("error FS0238"), "Expected F# signature order failure");
        Console.WriteLine("PASS F# edits, fresh-base graph recovery and signature order");
    }
}
