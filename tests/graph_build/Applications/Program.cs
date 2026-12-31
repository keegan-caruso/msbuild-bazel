using System.Runtime.InteropServices;

internal sealed partial class Qualification
{
    private static string Here => Combine(Rules, "tests/graph_build");
    private static string Sdk => Env("RULES_MSBUILD_DOTNET_ROOT", GetDirectoryName(Environment.ProcessPath!)!);
    private static string Dotnet => Combine(Sdk, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
    private static string Version => Env("USE_BAZEL_VERSION", File.ReadAllText(Combine(Rules, ".bazelversion")).Trim());
    private static bool MacArm => OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
    private static string Declaration => "dotnet.sdk(name=\"dotnet\",global_json=\"//:global.json\"" +
        (OperatingSystem.IsWindows() ? $",platforms=[\"win-{RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}\"]" : "") + ")\n";

    private static int Main(string[] args)
    {
        var suite = new Qualification();
        var options = new Options(args.Skip(1).ToArray());
        try
        {
            switch (args.FirstOrDefault())
            {
                case "native-aot" when args.Length >= 4: suite.Native(args[1], args[2], args[3], new(args[4..])); break;
                case "watch" when MacArm: suite.Watch(options); break;
                case "handoff" when args.Length == 2: suite.Handoff(Resolved(args[1])); break;
                case "self-test" when args.Length == 1: SelfTest(); break;
                case "editor": suite.Editor(options); break;
                case "editor-export" or "editor-zed": EditorCommand(options, args[0] == "editor-zed"); break;
                case "editor-receipt": Receipt(options); break;
                case "blazor" when args.Length == 1: suite.Blazor(); break;
                case "avalonia" when MacArm: suite.RunApp(options, true); break;
                case "blazor-wasm": suite.RunApp(options, false); break;
                default: throw new ArgumentException("See tests/graph_build/Applications/README.md for commands and host requirements.");
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void Replace(string file, string oldValue, string newValue)
    {
        string text = File.ReadAllText(file);
        Require(text.Contains(oldValue), "Missing edit anchor in " + file);
        File.WriteAllText(file, text.Replace(oldValue, newValue));
    }

    private static string NewRoot(string path)
    {
        Require(new DirectoryInfo(path).LinkTarget is null, "Expected a fresh directory");
        Fresh(path);
        return Resolved(path);
    }

    private static string Module(string workspace)
    {
        File.Copy(Combine(Rules, "global.json"), Combine(workspace, "global.json"));
        File.WriteAllText(Combine(workspace, "MODULE.bazel"), $"""
            module(name="graph_client")
            bazel_dep(name="rules_msbuild",version="0.0.0")
            local_path_override(module_name="rules_msbuild",path={Literal(Rules)})
            dotnet=use_extension("@rules_msbuild//msbuild:extensions.bzl","dotnet")
            {Declaration}use_repo(dotnet,"dotnet")
            register_toolchains("@dotnet//:all")
            """);
        return Combine(workspace, "BUILD.bazel");
    }

    private void RunApp(Options options, bool desktop)
    {
        string browser = desktop ? "" : options.Value("browser") ?? throw new ArgumentException("Expected --browser CHROME");
        string node = desktop ? "" : options.Value("node") ?? "node";
        string root = NewRoot(options.Paths(1).Single()), workspace = Combine(root, "workspace");
        CopyTree(Combine(Rules, "tests/fixtures", desktop ? "avalonia" : "blazor-wasm"), workspace);
        Replace(Combine(workspace, "MODULE.bazel"), "\"RULES_PATH\"", Literal(Rules));
        Result Invoke(string label, params string[] args) =>
            Run(workspace, ["--ignore_all_rc_files", "--output_base=" + Combine(root, "bazel"), .. args], Combine(root, label + ".log"), 1200);
        try
        {
            string[] caches = desktop ? [] : ["--remote_cache=", "--disk_cache="];
            Invoke("sync", ["run", "//:sync", "--jobs=2", .. caches]);
            if (!desktop) Invoke("sync-check", "run", "//:sync", "--jobs=2", "--", "--check");
            File.AppendAllText(Combine(workspace, "BUILD.bazel"), "\nload(\":graph.generated.bzl\", \"app_graph\")\n" +
                (desktop ? """
                    load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_binary")
                    app_graph(name="graph")
                    msbuild_graph_binary(name="app", graph=":graph", project="App/App.csproj")
                    """ : "app_graph(name=\"build\", retain_intermediates=True)\n"));
            string assets = Combine(root, "assets");
            if (!desktop)
            {
                const string id = "microsoft.aspnetcore.components.webassembly";
                var pin = Read(Combine(workspace, "nuget.lock.json"))["packages"]!.AsArray()
                    .Single(p => string.Equals((string)p!["id"]!, id, StringComparison.OrdinalIgnoreCase))!;
                string version = (string)pin["version"]!;
                string archive = Invoke("archives", "cquery", "@nuget//:archives", "--output=files").Output.Split('\n')
                    .Select(line => line.Trim()).Single(line => GetFileName(line) == $"{id}.{version}.nupkg");
                string execRoot = Invoke("root", "info", "execution_root").Output.Trim();
                string path = Combine(execRoot, archive);
                Require(Digest(path) == (string)pin["sha256"]!, "Static asset package mismatch");
                System.IO.Compression.ZipFile.ExtractToDirectory(path, Combine(assets, ".nuget", id, version));
                CopyTree(Combine(workspace, "App/wwwroot"), Combine(assets, "App/wwwroot"));
            }
            string? original = null;
            List<object> runs = [];
            string prefix = desktop ? "desktop-v" : "wasm-v";
            foreach (string label in new[] { prefix + "1", prefix + "2" })
            {
                if (original != null) Replace(Combine(workspace, desktop ? "App/MainWindow.axaml" : "App/Counter.razor"), prefix + "1", label);
                string graph = Combine(workspace, "bazel-bin", desktop ? "graph.graph" : "build.graph");
                string staged = Combine(graph, "workspace");
                if (desktop)
                {
                    var run = Invoke(label, "run", "--jobs=2", "//:app");
                    string receipt = $"platform=NSWindow content={label} clicks=2";
                    Require(run.Lines.Contains(receipt), receipt);
                }
                else
                {
                    Invoke(label, ["build", "//:build", "--jobs=2", "--output_groups=+intermediates", .. caches, $"--execution_log_json_file={Combine(root, label + "-execution.json")}"]);
                    var report = Read(Combine(graph, "report.json"));
                    Require((int)report["compilerTasks"]! == 1, "Expected one compiler task");
                    Write(Combine(root, label + "-graph.json"), report);
                }
                string dll = Digest(Combine(staged, "App/bin/Release/net11.0/App.dll"));
                Require(dll != original, "Markup edit did not change the compiled assembly");
                original = dll;
                if (!desktop)
                {
                    string site = Combine(root, label + "-site");
                    StageAssets(staged, site, assets, Combine(graph, "intermediates"));
                    var result = Run(root, [Combine(Here, "wasm_browser.mjs"), browser, site, label], seconds: 90, executable: node, success: null);
                    File.WriteAllText(Combine(root, label + "-browser.log"), result.Errors);
                    File.WriteAllText(Combine(root, label + "-browser.json"), result.Output);
                    Require(result.Status == 0, result.Errors);
                    var data = JsonNode.Parse(result.Output)!;
                    runs.Add(new { revision = label, dllSha256 = dll, compilerTasks = 1, browser = data["browser"],
                        architecture = data["architecture"], managedCount = data["managedCount"],
                        wasmResponses = data["requests"]!.AsArray().Count(r => ((string)r!["url"]!).EndsWith(".wasm", StringComparison.Ordinal)) });
                }
                Console.WriteLine($"{label} passed two clicks, assembly {dll}");
            }
            Invoke(desktop ? "sync-check" : "edited-sync-check", "run", "//:sync", "--jobs=2", "--", "--check");
            if (!desktop) Write(Combine(root, "summary.json"), new { sdk = "11.0.101", bazel = Version,
                packages = Read(Combine(workspace, "nuget.lock.json"))["packages"]!.AsArray().Count, runs });
        }
        finally { Invoke("shutdown", "shutdown"); }
    }
}
