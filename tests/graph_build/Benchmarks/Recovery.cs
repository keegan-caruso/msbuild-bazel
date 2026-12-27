using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

internal sealed partial class Qualification
{
    private void Recovery(Options options)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Unix mode comparisons require a POSIX host");
        bool defaults = options.Flag("defaults"), stable = options.Flag("stable");
        string? baseline = options.Value("baseline-rules");
        Require(!stable || OperatingSystem.IsLinux(), "Stable paths require Linux");
        Require(!defaults || !(stable || baseline != null), "Defaults require the current portable graph");
        var paths = options.Paths(2);
        string root = Resolved(paths[0]);
        Fresh(paths[1]);
        Dictionary<string, JsonNode> controls = [];
        string[] lanes = defaults ? ["staged", "default"] : ["branch", "staged", "split"];
        foreach (string lane in lanes)
        {
            var folder = Directory.CreateDirectory(Combine(paths[1], lane)).FullName;
            using var server = Interactive(Python, Host, "cache", Combine(folder, "cache"));
            try { MeasureRecovery(root, folder, lane, server, controls, stable, baseline); }
            finally { Close(server); }
        }
        if (defaults) CheckDefaults(root);
    }

    private static JsonNode Phase(Process server, bool readOnly)
    {
        server.StandardInput.WriteLine(readOnly ? "consumer" : "seed");
        return JsonNode.Parse(Receive(server))!;
    }

    private void MeasureRecovery(string root, string folder, string lane, Process server,
                                 Dictionary<string, JsonNode> controls, bool stable, string? baseline)
    {
        string url = $"http://127.0.0.1:{int.Parse(Receive(server))}";
        var groups = Groups([.. Enumerable.Repeat(8, 8)]);
        if (lane == "split")
            foreach (var (key, name) in new[] { ("leaf", "Leaf1"), ("middle", "Middle0") })
            {
                groups["branch0"].Remove(Project(name));
                groups[key] = [Project(name)];
            }
        string build = Inside(root, "BUILD.bazel"), source = Inside(root, "Leaf1/Code.cs");
        byte[] before = File.ReadAllBytes(build), original = File.ReadAllBytes(source);
        string body = Replace(Encoding.UTF8.GetString(original), "=> 1;", "=> 42;");
        string api = Replace(body, " }", " public static int Extra() => 123; }");
        string staging = stable ? "" : lane == "staged" ? "sandbox_inputs=False, " : baseline != null ? "sandbox_inputs=True, " : "";
        string extra = lane == "default" ? "" : $", cache_restore={!stable}, linux_stable_paths={stable}, {staging}partitions={Literal(groups)}";
        try
        {
            File.AppendAllText(build, $"\napp_graph(name=\"recovery\", profile_build=True{extra})\n");
            foreach (string name in new[] { "seed", "recovery", "noop", "body", "api" })
            {
                bool seed = name == "seed", recovery = name == "recovery", edit = name is "body" or "api", readOnly = recovery || name == "noop";
                Phase(server, readOnly);
                if (edit) File.WriteAllText(source, name == "body" ? body : api);
                else if (name != "noop") File.WriteAllBytes(source, original);
                string outputBase = Combine(folder, seed ? "producer" : "consumer"), trace = Combine(folder, name + ".json");
                List<string> command = ["--batch", "--output_base=" + outputBase, "build", "//:recovery",
                    "--override_module=rules_msbuild=" + Resolved(baseline ?? Rules), "--output_groups=+workspace,+diagnostics",
                    "--jobs=4", "--local_resources=cpu=4", "--extra_execution_platforms=//:restricted", "--disk_cache=",
                    "--remote_cache=" + url, "--remote_cache_async=false", "--remote_max_connections=8", "--remote_download_outputs=all",
                    "--remote_upload_local_results=" + (readOnly ? "false" : "true"), "--execution_log_json_file=" + trace];
                if (stable) command.Add("--strategy=MSBuildGraph=linux-sandbox");
                string log = Combine(folder, name + ".log");
                bool mac = OperatingSystem.IsMacOS();
                double seconds = Math.Round(Timed(() => Run(root, mac ? ["-l", Bazel, .. command] : [.. command], log,
                    executable: mac ? "/usr/bin/time" : null)), 3);
                var cache = Phase(server, readOnly);
                string output = Combine(root, "bazel-bin"), workspace = Combine(output, "recovery.graph/workspace");
                var files = Directory.GetFiles(workspace, "*", SearchOption.AllDirectories).ToDictionary(
                    path => GetRelativePath(workspace, path), path => OperatingSystem.IsWindows()
                        ? throw new PlatformNotSupportedException("Unix mode comparisons require a POSIX host")
                        : new object[] { Digest(path), (int)File.GetUnixFileMode(path) });
                var snapshot = JsonSerializer.SerializeToNode(files)!;
                Write(Combine(folder, name + ".outputs.json"), snapshot);
                controls.TryAdd(name, snapshot);
                Require(files.Count == 580 && JsonNode.DeepEquals(controls[name], snapshot), lane + " " + name);
                Require(Dot(root, Combine(workspace, "Entry/bin/Release/net11.0/Entry.dll")) == (edit ? "121" : "80"), "Wrong recovered value");
                int spawns = 0, actionHits = 0, restoreHits = 0, restoreExecuted = 0;
                long logicalInputBytes = 0;
                var reports = new List<JsonNode>();
                foreach (var action in RecoveryTools.ExecutionLog(trace, [], ["mnemonic", "cacheHit", "inputs", "listedOutputs"]))
                {
                    spawns++;
                    logicalInputBytes += (action["inputs"]?.AsArray() ?? []).Sum(input => long.Parse(input!["digest"]?["sizeBytes"]?.ToString() ?? "0"));
                    bool hit = (bool?)action["cacheHit"] == true;
                    if ((string?)action["mnemonic"] == "MSBuildGraphRestore")
                    {
                        if (hit) restoreHits++;
                        else restoreExecuted++;
                    }
                    if ((string?)action["mnemonic"] != "MSBuildGraph") continue;
                    if (hit) { actionHits++; continue; }
                    string graph = action["listedOutputs"]!.Deserialize<string[]>()!.First(p => p.Contains(".graph/") || p.EndsWith(".graph", StringComparison.Ordinal));
                    reports.Add(Read(Combine(output, GetFileName(graph.Split(".graph")[0]) + ".graph/report.json")));
                }
                int compilerTasks = reports.Sum(r => (int)r["compilerTasks"]!);
                var row = JsonSerializer.SerializeToNode(new
                {
                    seconds, lane, @case = name, stable, executed = reports.Count, actionHits, files = files.Count, cacheBytes = cache["cacheBytes"],
                    spawns, logicalInputBytes, artifactBytes = files.Keys.Sum(file => new FileInfo(Combine(workspace, file)).Length),
                    restoreExecuted, restoreHits, compilerTasks, runnerAllocatedBytes = reports.Sum(r => (long)r["runnerAllocatedBytes"]!)
                })!;
                if (recovery)
                    foreach (string key in new[] { "acReads", "casReads" }) row[key] = cache[key]!.DeepClone();
                if (mac) row["maxRssBytes"] = long.Parse(Regex.Match(File.ReadAllText(log), @"(\d+)\s+maximum resident set size").Groups[1].Value);
                if (seed)
                {
                    var runner = Directory.EnumerateFiles(Combine(outputBase, "execroot/_main/bazel-out"), "GraphBuild.dll", SearchOption.AllDirectories)
                        .First(p => p.Contains("/bin/") && p.EndsWith(".runner/GraphBuild.dll", StringComparison.Ordinal));
                    row["runnerBytes"] = new FileInfo(runner).Length;
                    row["runnerTreeBytes"] = Directory.EnumerateFiles(GetDirectoryName(runner)!, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
                }
                Print(row);
                Write(Combine(folder, name + ".summary.json"), row);
                void Check(bool valid) => Require(valid, row.ToString());
                if (recovery)
                {
                    Check(baseline != null || (actionHits == groups.Count && reports.Count == 0));
                    Check((int)cache["acReads"]! > 0 && (int)cache["casReads"]! > 0);
                }
                if (readOnly) Check(JsonNode.DeepEquals(controls["seed"], snapshot) && restoreExecuted == 0 &&
                    (recovery || reports.Count == 0) && (int)cache["uploads"]! == 0);
                if (!stable) Check(restoreExecuted == (seed ? 1 : 0) && restoreHits == (recovery ? 1 : 0));
                if (seed) Check(compilerTasks == 73);
                Check(!Path.Exists(Combine(folder, "cache/rules-msbuild/ac")));
                if (baseline == null) Check(reports.All(r => !r.AsObject().Any(p => p.Key is "hits" or "misses" or "remote" or "materialization")));
                if (!stable && lane == "staged") Check(reports.All(r => r["sandboxInputCount"] == null));
                if (!stable && lane is "default" or "split" && seed && mac && RuntimeInformation.OSArchitecture == Architecture.Arm64)
                {
                    Check(reports.All(r => (int?)r["sandboxInputCount"] > 0));
                    if (baseline == null) Check(reports.Sum(r => (int)r["directReferenceCount"]!) > 0);
                }
                if (lane == "default" && edit) Check(reports.Count == 1 && compilerTasks == 8);
                if (baseline == null && lane == "split" && edit)
                {
                    var entry = Read(Combine(root, "graph.generated.json"))["Projects"]![Entry]!["Configurations"]![0]!;
                    bool pruned = !stable && (bool?)entry["CompilerReferencesComplete"] == true;
                    Check(compilerTasks == (name == "body" ? 1 : pruned ? 2 : 3));
                }
            }
        }
        finally { File.WriteAllBytes(source, original); File.WriteAllBytes(build, before); }
    }

    private void CheckDefaults(string root)
    {
        string build = Inside(root, "BUILD.bazel"), project = Inside(root, Project("Leaf1"));
        byte[] before = File.ReadAllBytes(build), original = File.ReadAllBytes(project);
        try
        {
            File.AppendAllText(build, """

                app_graph(name="no_plan", partitions=None)
                app_graph(name="no_cache", cache_restore=False)
                app_graph(name="retained", retain_intermediates=True)
                app_graph(name="staged_default", sandbox_inputs=False)

                """);
            var labels = Run(root, ["--batch", "query", "//:*"]).Lines;
            foreach (var name in new[] { "no_plan", "no_cache", "retained" })
                Require(!labels.Contains($"//:{name}_restore") && !labels.Any(l => l.StartsWith($"//:{name}__", StringComparison.Ordinal)), name);
            Require(labels.Contains("//:staged_default_restore") && labels.Contains("//:staged_default__contracts"), "No staged defaults");
            Edit(project, "</Project>", """<Target Name="NotAllowed"/></Project>""");
            var result = Run(root, ["--batch", "build", "//:sync", "--extra_execution_platforms=//:restricted"], success: false);
            Require(result.Log.Contains("Reference inference requires reviewed SDK projects"), result.Log);
        }
        finally { File.WriteAllBytes(build, before); File.WriteAllBytes(project, original); }
    }
}
