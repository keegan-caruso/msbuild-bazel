using System.IO.Compression;

internal sealed partial class Qualification
{
    private JsonNode Prepare(string root, int[] sizes, int kib, string plan, bool restricted, string? profile,
                             bool executable, bool ordinary, bool sandbox, bool share, string sdkVersion = ReleaseSdkVersion)
    {
        Generate(root, sizes, kib, Rules, sdkVersion: sdkVersion);
        if (executable) Executable(root, true);
        var mappings = Mappings(executable, ordinary ? "false" : null);
        if (profile != null) mappings["partitioning"] = new JsonObject { ["profile"] = Read(profile) };
        Write(Combine(root, "mappings.json"), mappings);
        const string prefix = "PROJECT_SYNC_PARTITIONS ";
        var output = Dot(Rules, Tool("ProjectSync"), root, Combine(Sdk, "sdk", sdkVersion), Entry, "--mappings", "mappings.json", "--partition-report");
        var graph = JsonNode.Parse(output.Split('\n').Single(x => x.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..])!;
        var groups = Groups(sizes);
        if (plan == "paired")
            for (int i = 1; i < sizes.Length; i += 2)
            {
                groups[$"branch{i - 1}"].AddRange(groups[$"branch{i}"]);
                groups.Remove($"branch{i}");
            }
        var options = plan switch
        {
            "auto" => "partitions=\"auto\"",
            "whole" => "split_outputs=True",
            "plain" => "split_outputs=False",
            _ => "partitions=" + Literal(groups)
        };
        if (share) options += ", share_restore=True";
        if (sandbox) options += ", sandbox_inputs=True";
        if (restricted) File.AppendAllText(Combine(root, "MODULE.bazel"), "bazel_dep(name=\"platforms\", version=\"1.1.0\")\n");
        File.WriteAllText(Combine(root, "BUILD.bazel"), $"""
            load(":graph.generated.bzl", "app_graph")
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_layout")
            app_graph(name="grouped", profile_build=True, {options})
            msbuild_graph_layout(name="result",graph=":grouped",project="Entry/Entry.csproj")
            {(restricted ? Restricted : "")}

            """);
        Require(graph["projects"] is JsonArray, "ProjectSync reported an ineligible graph");
        // The automatic plan can select one whole graph and omit groups.
        if (plan == "auto") groups = graph["plan"]!["groups"]?.Deserialize<Dictionary<string, List<string>>>() ?? [];
        graph["benchmarkGroups"] = JsonSerializer.SerializeToNode(plan is "whole" or "plain" || groups.Count == 0
            ? new Dictionary<string, List<string>> { ["grouped"] = [.. graph["projects"]!.AsArray().Select(p => (string)p!["path"]!)] }
            : groups.ToDictionary(k => "grouped__" + k.Key, k => k.Value));
        return graph;
    }

    private static List<JsonObject> Actions(string profile, string output, List<string> sdkActions)
    {
        using var file = File.OpenRead(profile);
        using var stream = new GZipStream(file, CompressionMode.Decompress);
        List<JsonObject> rows = [];
        foreach (var item in JsonNode.Parse(stream)!["traceEvents"]!.AsArray().OfType<JsonObject>())
        {
            if ((string?)item["cat"] != "action processing") continue;
            string name = (string)item["name"]!;
            var parts = name.Split(' ', 2);
            if (parts[0] is "SourceSdkLayout" or "SourceSdkBuild" or "SourceComponentBuild" or "MSBuildSdkDigest"
                or "DotnetSdkRuntime" or "MSBuildGraphContract") sdkActions.Add(name);
            if (parts[0] != "MSBuildGraph") continue;
            string target = GetFileName(parts[1].Split(".graph/")[0]);
            var report = Read(Combine(output, target + ".graph/report.json"));
            var ops = new JsonObject();
            foreach (var (key, value) in report["operations"]?.AsObject() ?? [])
                if (key is "restoreEntry" or "staticGraphRestore" or "batchRestore" or "projectEvaluation" or "externalProjectLoad"
                    or "partitionProjectLoad" or "projectLoad" or "sdkHash") ops[key] = value?.DeepClone();
            JsonObject row = new()
            {
                ["target"] = target, ["actionSeconds"] = (double)item["dur"]! / 1e6, ["operations"] = ops,
                ["externalCount"] = report["externalProjects"]?.AsArray().Count ?? 0
            };
            foreach (string key in new[] { "compilerSeconds", "runnerAllocatedBytes", "buildNodeEvaluations", "sandboxInputCount",
                 "compilerTasks", "restoreSeconds", "evaluationSeconds", "executionSeconds" })
                row[key] = report[key]?.DeepClone();
            rows.Add(row);
        }
        return rows;
    }

    private void Partitions(Options options, bool sdk)
    {
        string shape = options.Value("shape") ?? (sdk ? "73" : "273");
        int[] sizes = shape switch
        {
            "17" => [3, 3, 3, 3], "irregular" => [.. Enumerable.Range(0, 16).Select(n => 31 - 2 * n)],
            "73" => [.. Enumerable.Repeat(8, 8)], "273" => [.. Enumerable.Repeat(16, 16)], "1057" => [.. Enumerable.Repeat(32, 32)],
            _ => throw new ArgumentException("Unknown shape: " + shape)
        };
        var plan = options.Value("plan") ?? (sdk ? "auto" : "manual");
        bool restricted = options.Flag("restricted");
        string? compare = options.Value("compare"), profile = sdk ? null : options.Value("profile");
        int kib = sdk ? 1024 : int.Parse(options.Value("kib") ?? "1024"), jobs = sdk ? 2 : options.Positive("jobs") ?? 2;
        Require(plan is "auto" or "paired" or "manual" or "whole" || (sdk && plan == "plain"), "Unknown plan");
        Require(profile == null || plan == "auto", "--profile requires --plan auto");
        string? seed = sdk ? options.Value("source-workspace") : null, archive = sdk ? options.Value("archive") : null;
        bool managed = sdk && options.Flag("managed-only"), native = sdk && options.Flag("native-runfiles");
        bool share = sdk && options.Flag("share-restore"), ordinary = sdk && options.Flag("ordinary-restore");
        bool sandbox = sdk && options.Flag("sandbox-inputs"), compact = sdk && options.Flag("compact-jvm");
        string[] extra = sdk ? [.. options.Values("bazel-option")] : [];
        Require(!sdk || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "Native SDK benchmarks require macOS or Linux");
        Require(!sdk || ((seed == null) != (archive == null) && !(seed != null && managed)), "Expected --source-workspace or --archive [--managed-only]");
        Require(!(share && ordinary) && (!(share || sandbox) || plan is not ("plain" or "whole")), "Invalid partition options");
        string folder = options.Paths(1)[0];
        Fresh(folder);
        string root = Combine(Resolved(folder), "workspace");
        string sdkVersion = seed != null ? SourceSdkVersion : archive != null ? ArchiveSdkVersion(archive) : ReleaseSdkVersion;
        var graph = Prepare(root, sizes, kib, plan, restricted, profile, sdk, ordinary, sandbox, share, sdkVersion);
        if (sdk) graph["sdk"] = seed == null ? ArchiveSdk(root, archive!, managed) : SourceSdk(root, seed);
        Write(Combine(folder, "graph.json"), graph);
        List<string> command = ["--batch", "--output_base=" + Combine(folder, "bazel")];
        if (compact) command.AddRange(["--host_jvm_args=-XX:TieredStopAtLevel=1", "--host_jvm_args=-XX:+UseSerialGC", "--host_jvm_args=-Xmx384m"]);
        command.AddRange(["build", "//:grouped", "//:result", "--output_groups=+diagnostics", $"--jobs={jobs}", .. extra]);
        if (native)
        {
            File.WriteAllText(Combine(root, "message.txt"), "content");
            using var build = File.AppendText(Combine(root, "BUILD.bazel"));
            build.WriteLine("""load("@rules_msbuild//msbuild:defs.bzl","msbuild_graph_binary","msbuild_graph_test")""");
            foreach (var kind in new[] { "binary", "test" })
            {
                build.WriteLine($$"""msbuild_graph_{{kind}}(name="native_{{kind}}",graph=":grouped",project="Entry/Entry.csproj",native_runfiles=True,data_paths={"message.txt":"data/message.txt"})""");
                command.Add("//:native_" + kind);
            }
        }
        if (restricted) command.Add("--extra_execution_platforms=//:restricted");
        string[] edits = ["Entry", "Middle0", "Leaf0", "Leaf1"];
        var cases = sdk ? Cases(sizes) : new[] { "seed", "noop" }.Concat(edits).Concat(edits.Select(s => s + "-api")).Select(s => (s, 0));
        foreach (var (name, expected) in cases)
        {
            if (name is not ("seed" or "noop"))
            {
                string source = Combine(root, name.Split('-')[0], "Code.cs");
                if (name.EndsWith("-api", StringComparison.Ordinal)) Edit(source, "{ public", "{ public const int Added = 42; public");
                else Edit(source, "=> 1", "=> 2");
            }
            var trace = Combine(folder, name + ".profile.gz");
            var original = sandbox ? Inputs(root, graph) : null;
            var output = Combine(root, "bazel-bin");
            JsonNode? memory = null;
            double elapsed;
            if (sdk)
            {
                var measurement = Combine(folder, name + ".memory.json");
                Run(root, [Host, "measure", measurement, Bazel, .. command, "--profile=" + trace], executable: Python);
                memory = Read(measurement);
                elapsed = (double)memory[0]!;
            }
            else elapsed = Timed(() => Run(root, [.. command, "--profile=" + trace]));
            Require(!sandbox || JsonNode.DeepEquals(original, Inputs(root, graph)), "Build changed checkout inputs");
            List<string> sdkActions = [];
            var rows = Actions(trace, output, sdkActions);
            int tasks = rows.Sum(row => (int)row["compilerTasks"]!), count = graph["projects"]!.AsArray().Count;
            if (name == "seed") Require(tasks == count, "Incomplete seed");
            else if (name == "noop") Require(rows.Count == 0, "Unexpected no-op work");
            string layout = Combine(output, "result.layout");
            var hashes = Directory.GetFiles(layout).ToDictionary(path => GetFileName(path), Digest);
            Require(hashes.Count == 2 * count + (sdk ? 2 : 1), "Incomplete layout: " + name);
            if (compare != null) Require(JsonNode.DeepEquals(Read(Combine(compare, name + ".json"))["hashes"], JsonSerializer.SerializeToNode(hashes)), "Output differs: " + name);
            var report = new JsonObject { ["seconds"] = elapsed };
            if (sdk)
            {
                int Number(string action) => sdkActions.Count(s => s.StartsWith(action + " ", StringComparison.Ordinal));
                if (name == "seed")
                {
                    Require(Number("SourceSdkLayout") > 0 && (archive == null || Number("SourceSdkLayout") == 1), "SDK layout count");
                    if (seed != null) Require(Number(graph["sdk"]!["components"] == null ? "SourceSdkBuild" : "SourceComponentBuild") > 0, "Missing SDK production");
                }
                else Require(sdkActions.Count == 0 && (name == "noop" || tasks > 0), "Unexpected SDK rebuild or missing compilation");
                if (sandbox) Require(Number("MSBuildGraphContract") == (name == "seed" ? 1 : 0) && rows.All(r => (int?)r["sandboxInputCount"] > 0)
                    && (!share || Number("MSBuildSdkDigest") == 0), "Missing sandbox inputs or unexpected digest");
                var sdkLayout = Directory.GetDirectories(Combine(root, "bazel-out"), "*-exec*").Select(p => Combine(p, "bin/layout")).Single(Directory.Exists);
                string value = Run(layout, [Combine(layout, "Entry.dll")], executable: Combine(sdkLayout, "dotnet")).Output.Trim();
                Require(value == $"{expected} {RuntimeVersion(sdkVersion)}", value);
                if (native)
                {
                    Require(archive == null || Number("DotnetSdkRuntime") == 0, "Unexpected runtime action");
                    CheckRunfiles(root, sdkLayout, output, value, hashes, archive != null);
                }
                report = JsonSerializer.SerializeToNode(new
                {
                    @case = name, seconds = elapsed, maxRssBytes = memory![1], processTree = memory[2], tasks, output = value,
                    sdkBytes = Bytes(sdkLayout), graphBytes = Bytes(Directory.GetDirectories(output, "grouped*.graph")),
                    layoutBytes = Bytes(layout), sdkActions
                })!.AsObject();
                Print(report);
            }
            else Console.WriteLine($"{name} {elapsed:F3} seconds, {rows.Count} actions, {tasks} compiler tasks");
            report["hashes"] = JsonSerializer.SerializeToNode(hashes);
            report["actions"] = JsonSerializer.SerializeToNode(rows);
            Write(Combine(folder, name + ".json"), report);
        }
    }
}
