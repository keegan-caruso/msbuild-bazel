internal sealed partial class Scenario
{
    private const string StrictLock = "--lockfile_mode=error", Greeting = "Hello from MSBuild and Bazel";
    private const string SdkExtension = """
        bazel_dep(name="rules_msbuild",version="0.0.0")
        local_path_override(module_name="rules_msbuild",path="../msbuild-bazel")
        dotnet=use_extension("@rules_msbuild//msbuild:extensions.bzl","dotnet")

        """;

    private string SdkBatch(string name, string[] args, bool fail = false, string? binary = null)
    {
        string[] command = ["--batch", "--ignore_all_rc_files", $"--output_base={Scratch}/{name}", ..args];
        binary ??= Env("BIT_BAZEL_BINARY");
        return fail ? RunFails(binary, command) : Run(binary, command);
    }

    private string[] SdkCache(bool fallback = false)
    {
        string cache = Env("RULES_MSBUILD_TEST_REPOSITORY_CACHE");
        if (cache.Length == 0 && fallback) cache = Scratch + "/repository-cache";
        return cache == "" ? [] : ["--repository_cache=" + cache];
    }

    private void SdkOffline(params string[] args)
    {
        if (!Run(Env("BIT_BAZEL_BINARY"), "--version").Trim().StartsWith("bazel 9.3.")) return;
        Write(Scratch + "/downloader.config", "block .*\n");
        SdkBatch("blocked", [..args, StrictLock, "--downloader_config=" + Scratch + "/downloader.config", ..SdkCache()]);
    }

    private void SdkClone(string name, Action body, params string[] inputs)
    {
        var dir = Path.Combine(Scratch, name);
        Directory.CreateDirectory(dir);
        foreach (var path in new[] { ModuleFile, ModuleLock, BuildFile, "global.json" }.Concat(inputs))
            Copy(path, Path.Combine(dir, Path.GetFileName(path)));
        In(dir, body);
    }

    private static string SdkUri(string file) => new Uri(Path.GetFullPath(file)).AbsoluteUri;

    // A fixture may already select multiple SDKs. Replace the entire pin and
    // optional platform list together for tests with their own SDK metadata.
    private const string GlobalPin = """global_json = "//:global.json",""";

    private static string FixtureSdk(string module, string attributes) =>
        Regex.Replace(module, Regex.Escape(GlobalPin) + @"(\s*platforms = \[[^\]]*\],)?", _ => attributes);

    private void WindowsSdk()
    {
        if (!OperatingSystem.IsWindows()) return;
        string module = Read(ModuleFile);
        const string list = "platforms = [";
        if (!module.Contains(list, StringComparison.Ordinal))
            Replace(ModuleFile, GlobalPin, $"{GlobalPin} {list}\"{Rid}\"],");
        else if (!module.Contains($"\"{Rid}\"", StringComparison.Ordinal))
            Replace(ModuleFile, list, $"{list}\"{Rid}\",");
    }

    private void SelectSdk(string version = "10.0.302", string tfm = "net10.0", string? metadata = null, bool arm = false)
    {
        Write("global.json", JsonSerializer.Serialize(new { sdk = new { version, rollForward = "disable" } }));
        foreach (string path in Directory.GetDirectories(".").Where(x => !Path.GetFileName(x).StartsWith("bazel-"))
            .SelectMany(x => Directory.GetFiles(x, "*.csproj")))
            Write(path, Read(path).Replace("net11.0", tfm));
        if (metadata == null) return;
        string platforms = arm ? " platforms = [\"linux-arm64\"]," : "";
        Write(ModuleFile, FixtureSdk(Read(ModuleFile), $"{GlobalPin}{platforms} metadata_urls = [\"{SdkUri(metadata)}\"],"));
    }

    // These scenarios explicitly exercise source-tree publication and the generated macro.
    // The example itself consumes its contract directly from a Bazel action.
    private static void QuickstartSync() => Write(BuildFile, """
        load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_binary", "msbuild_graph_test")
        load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")
        exports_files(["global.json"])
        msbuild_sync(name = "sync", projects = ["App/App.csproj", "Tests/Tests.csproj"])

        """);

    private static void QuickstartTargets() => Append(BuildFile, """

        load(":graph.generated.bzl", "app_graph")
        app_graph(name = "graph")
        msbuild_graph_binary(name="app", graph=":graph", project="App/App.csproj")
        msbuild_graph_test(name="tests", graph=":graph", project="Tests/Tests.csproj")

        """);

    private string[] SdkOptions(string variable) => Env(variable) is { Length: > 0 } url
        ? ["--disk_cache=", "--remote_cache=" + url, "--remote_cache_async=false", "--remote_download_outputs=all"]
        : ["--disk_cache=", "--remote_cache="];

    private string SdkProducts(string row)
    {
        const string dir = "bazel-bin/graph.graph/workspace";
        var files = new[] { "App", "Library", "Tests" }.SelectMany(p => Directory.GetFiles($"{dir}/{p}/bin", "*", SearchOption.AllDirectories));
        var products = string.Concat(files.Order(StringComparer.Ordinal).Select(p => $"{Hash(p)}  {Path.GetRelativePath(dir, p)}\n"));
        Write($"{Temp}/{row}.sha256", products);
        return products;
    }

    private void NativeSdk()
    {
        string architecture = "ARCH: " + (Rid.EndsWith("-arm64") ? "Arm64" : "X64");
        string[] options = ["--disk_cache=", "--remote_cache="];
        string Reference() => Hash("bazel-bin/build.graph/workspace/Data/obj/Release/net10.0/ref/Data.dll");
        void Smoke(string stage, string revision, bool publish)
        {
            foreach (var app in publish ? new[] { "app", "published_app" } : ["app"])
            {
                var output = Bazel(["run", "//:" + app, ..options, "--", "--smoke"]);
                Write($"{Temp}/{stage}-{app}.log", output);
                Contains(output, "HTTP: " + revision);
                Contains(output, architecture);
            }
            var tests = Bazel(["test", "//:tests", "//:web_test", "//:published_test", ..options, "--test_output=all"]);
            Write($"{Temp}/{stage}-tests.log", tests);
            Contains(tests, "UNIT: " + revision);
        }
        Smoke("seed", "warehouse-v1", true);
        var before = Reference();
        const string file = "Data/CatalogStore.cs";
        Replace(file, "warehouse-v1", "warehouse-v2");
        Smoke("body", "warehouse-v2", false);
        Check(Reference() == before, "Body edit changed Data reference");
        Replace(file, "    public static string Revision()", "    public static int ApiVersion() => 2;\n    public static string Revision()");
        Smoke("api", "warehouse-v2", true);
        Check(Reference() != before, "API edit preserved Data reference");
        Check(!File.Exists(Contract) && !File.Exists(GraphDefs), "Build published workspace graphs");
        Shutdown();
        SdkClone("recovery", () =>
        {
            var output = SdkBatch("native-recovery", ["test", "//:tests", "//:published_test", ..options, StrictLock, "--test_output=all", ..SdkCache(true)]);
            Write(Temp + "/recovery.log", output);
            Contains(output, "UNIT: warehouse-v2");
            Contains(output, "HTTP: warehouse-v2");
            Contains(output, architecture);
        }, "Domain", "Data", "Services", "Web", "Tests", "NuGet.Config", "Directory.Build.props", "Directory.Packages.props",
            "mappings.json", "nuget.lock.json");
    }

    private void SdkVersions()
    {
        var template = Scratch + "/template";
        Copy(Consumer, template);
        var options = SdkOptions("SDK_VERSION_CACHE_URL");
        foreach (var file in Env("SDK_VERSION_METADATA").Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var sdk = Json(file)["releases"]![0]!["sdk"]!;
            var version = sdk["version"]!.ToString();
            var tfm = "net" + string.Join('.', sdk["runtime-version"]!.ToString().Split('.').Take(2));
            In(Scratch, () => { Delete(Consumer); Copy(template, Consumer); });
            Copy(file, "sdk-metadata.json");
            SelectSdk(version, tfm, "sdk-metadata.json", true);
            QuickstartSync();
            OutputBase = $"{Scratch}/{version}-seed/bazel";
            Bazel("run", "//:sync");
            QuickstartTargets();
            void App(string row)
            {
                var output = Bazel(["run", "//:app", ..options]);
                Write($"{Temp}/{version}-{row}.log", output);
                Contains(output, Greeting);
            }
            void Test(params string[] flags) => Bazel(["test", "//:tests", ..options, "--test_output=errors", ..flags]);
            App("app");
            Test();
            Bazel("run", "//:sync", "--", "--check");
            void Adapter(string name, string dir)
            {
                Check(Json($"{dir}/{name}.runtimeconfig.json")["runtimeOptions"]!["tfm"]!.ToString() == tfm, name);
                Check(Json($"{dir}/{name}.deps.json")["libraries"]!.AsObject().Any(x => x.Key.StartsWith("Microsoft.Build/")), name);
            }
            Adapter("ProjectSync", Path.GetDirectoryName(Directory.EnumerateFiles("bazel-out", "ProjectSync.runtimeconfig.json", SearchOption.AllDirectories).First())!);
            Adapter("GraphBuild", Path.GetDirectoryName(Directory.EnumerateFiles("bazel-out", "GraphBuild.runtimeconfig.json", SearchOption.AllDirectories).First())!);
            Check(Json("graph.generated.json")["SdkVersion"]!.ToString() == version, version);
            var seed = SdkProducts(version + "-seed");
            string Reference() => Hash($"bazel-bin/graph.graph/workspace/Library/obj/Release/{tfm}/ref/Library.dll");
            var reference = Reference();
            Write($"{Temp}/{version}-ref.sha256", reference);
            const string source = "Library/Message.cs";
            Replace(source, $"=> \"{Greeting}\";", "=> string.Concat(\"Hello from \", \"MSBuild and Bazel\");");
            App("body");
            Check(SdkProducts(version + "-body") != seed && Reference() == reference, "Expected implementation-only edit");
            Replace(source, "public static string Text()", "public static int Added() => 42;\n    public static string Text()");
            Test();
            Check(Reference() != reference, "API change did not update reference");
            var api = SdkProducts(version + "-api");
            Shutdown();
            Delete("sdk-metadata.json");
            OutputBase = $"{Scratch}/{version}-recovery/bazel";
            var log = $"{Temp}/{version}-recovery.execution.json";
            Test(StrictLock, "--execution_log_json_file=" + log);
            Check(SdkProducts(version + "-recovery") == api, "Recovery bytes");
            if (Env("SDK_VERSION_CACHE_URL") != "")
            {
                RemoteHits(log, ("MSBuildGraph", 1));
                Shutdown();
                OutputBase = $"{Scratch}/{version}-fresh/bazel";
                Test(StrictLock, "--noremote_accept_cached", "--remote_upload_local_results=false");
                var report = Json("bazel-bin/graph.graph/report.json");
                Check((int)report["evaluatedProjects"]! >= 3 && !report.AsObject().ContainsKey("hits"), report.ToString());
                Check(SdkProducts(version + "-fresh") == api, "Rebuild bytes");
            }
            Shutdown();
            Delete($"{Scratch}/{version}-seed", $"{Scratch}/{version}-recovery", $"{Scratch}/{version}-fresh");
        }
    }
}
