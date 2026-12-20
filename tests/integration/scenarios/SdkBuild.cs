using System.Diagnostics;

internal sealed partial class Scenario
{
    private const string AppProject = "App/App.csproj", LibraryCode = "Library/Code.cs", AppGraph = "app_graph(name=\"graph\"";
    private string Authored => Scratch + "/authored";

    private void StagePackages(string source, params string[] labels)
    {
        Bazel(["build", ..labels]);
        var root = BazelStdout("info", "execution_root").Trim();
        foreach (var label in labels)
        {
            var files = BazelStdout("cquery", label, "--output=files");
            foreach (var path in files.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var input = Path.Combine(root, path);
                string[] archives = Directory.Exists(input) ? Directory.GetFiles(input, "*.nupkg", SearchOption.AllDirectories) : [input];
                foreach (string archive in archives.Where(p => p.EndsWith(".nupkg")))
                    Copy(archive, source + "/.package-source/" + Path.GetFileName(archive));
            }
        }
    }

    // Compare plain and graph MSBuild in their own workspaces with the same debug roots as GraphBuild.
    private static string RawMsbuild(string sdk, string workspace, params string[] args)
    {
        var home = Directory.CreateDirectory(workspace + "-scratch").FullName;
        return Run("env", ["-i", "--chdir=" + workspace, "PATH=/usr/bin:/bin", "LANG=C.UTF-8", "TZ=UTC",
            "DOTNET_ROOT=" + sdk, "DOTNET_HOST_PATH=" + sdk + "/dotnet", "NUGET_PACKAGES=" + workspace + "/.nuget",
            "HOME=" + home, "DOTNET_CLI_HOME=" + home, "TMPDIR=" + home, "DOTNET_CLI_TELEMETRY_OPTOUT=1",
            "DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1", "DOTNET_NOLOGO=1", "MSBUILDDISABLENODEREUSE=1",
            sdk + "/dotnet", "msbuild", "-p:Configuration=Release", "-p:UseSharedCompilation=false",
            $"-p:PathMap={workspace}=/_/workspace%2C{sdk}=/_/sdk", ..args]);
    }

    private string SdkRawBuild(string sdk, string source, string row, string project, bool graph,
        string target = "Build", string property = "", bool parallel = true)
    {
        var dir = Scratch + "/" + row;
        Copy(source, dir);
        string[] mode = graph ? ["-graphBuild"] : [];
        string[] jobs = parallel ? ["-m:4"] : [];
        var output = RawMsbuild(sdk, dir, [project, "-restore", "-t:" + target, ..jobs, ..mode,
            .. property == "" ? Array.Empty<string>() : [property]]);
        Write($"{Temp}/{row}.log", output);
        return dir;
    }

    private string SdkDigests(string dir, string row, params string[] products)
    {
        var text = string.Concat(products.Select(p => $"{Hash(Path.Combine(dir, p))}  {p}\n"));
        Write($"{Temp}/{row}.sha256", text);
        return text;
    }

    private (string Sdk, string Digests) SdkBaseline(string[] products, bool worker = false, bool utility = false)
    {
        foreach (var file in Directory.GetFileSystemEntries(Consumer).Where(p => !Path.GetFileName(p).StartsWith("bazel-")))
            Copy(file, Path.Combine(Authored, Path.GetFileName(file)));
        var sdk = SdkRoot();
        StagePackages(Authored, utility ? ["@traversal_sdk//file", "@notargets_sdk//file"] : ["@packages//:archives"]);
        if (!worker)
            Write(Authored + "/NuGet.Config", """<configuration><packageSources><clear/><add key="declared" value=".package-source"/></packageSources></configuration>""");
        string Raw(string row, bool graph) =>
            SdkDigests(SdkRawBuild(sdk, Authored, row, utility ? "dirs.proj" : AppProject, graph), row, products);
        var ordinary = Raw("raw-ordinary", false);
        Check(ordinary == Raw("raw-graph", true), "Raw graph parity");
        PackageSync(check: utility);
        return (sdk, ordinary);
    }

    private static void DeclareSdkApp(string test) =>
        Append(BuildFile, $"""

            load(":graph.generated.bzl", "app_graph")
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_binary", "msbuild_graph_test")
            app_graph(name="graph")
            msbuild_graph_binary(name="app", graph=":graph", project="App/App.csproj")
            msbuild_graph_test(name="{test}", graph=":graph", project="App/App.csproj")

            """);

    private static void SdkEntry(string oldProject, string newProject) =>
        Replace(BuildFile, $"projects = [\"{oldProject}\"]", $"projects = [\"{newProject}\"]");

    private void SdkBuild(string row, string[] options, string? expected, params string[] skipped)
    {
        var timer = Stopwatch.StartNew();
        var bep = $"{Temp}/{row}.bep";
        string[] command = expected == null ? ["build", "//:proof"] : ["run", "//:app"];
        var output = Bazel([..command, ..options, "--build_event_json_file=" + bep]);
        Write($"{Temp}/{row}.log", output);
        if (expected != null) Contains(output, expected);
        var report = Json(GraphReport);
        Check((int)report["evaluatedProjects"]! > 0 && (bool)report["preparedRestore"]!
            && !report.AsObject().ContainsKey("hits") && !report.AsObject().ContainsKey("misses"), row);
        Copy(GraphReport, $"{Temp}/{row}-report.json");
        var timing = $"{row}\t{timer.Elapsed.TotalSeconds:F3}\t{report["evaluatedProjects"]}";
        Append(Temp + "/timings.tsv", timing + "\n");
        Console.WriteLine(timing);
        if (skipped.Length == 0) return;
        var metrics = Actions(bep).Select(a => a["buildMetrics"]).First(m => m != null)!;
        var actions = metrics["actionSummary"]!["actionData"]?.AsArray() ?? [];
        foreach (string name in skipped)
            Check(!actions.Any(a => (string?)a!["mnemonic"] == name && (a["actionsExecuted"]?.ToString() ?? "0") != "0"),
                $"Unexpected {name} during {row}");
    }

    private static void SdkLibraryEdit(bool api)
    {
        if (api) Write(LibraryCode, "public class Library { public static int Value() => 2; public static int Extra() => 3; }\n");
        else Replace(LibraryCode, "Value() => 1", "Value() => 2");
    }

    private string[] SdkClean(string test)
    {
        Bazel("test", "//:" + test, Sandbox, "--test_output=errors");
        Bazel("clean");
        return [Sandbox, "--remote_cache=", "--disk_cache="];
    }
}
