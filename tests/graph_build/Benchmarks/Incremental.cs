internal sealed partial class Qualification
{
    private const string EntryBin = "Entry/bin/Release/net11.0/";

    private void Incremental(Options options)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Incremental controls require a POSIX host");
        int projects = options.Positive("projects") ?? 1000;
        int warmNoops = options.Positive("warm-noops") ?? 0;
        var feed = options.Value("feed");
        bool locked = feed != null;
        bool grouped = options.Flag("grouped");
        bool entryLayoutOnly = options.Flag("entry-layout-only");
        Require(!entryLayoutOnly || grouped, "Use --entry-layout-only with --grouped");
        string workspaceLayout = options.Flag("flat-workspace") ? "flat" : "nested";
        string projectPrefix = IncrementalPrefix(workspaceLayout);
        string? comparison = options.Value("compare");
        Require(grouped == (comparison != null), "Use --grouped with --compare pointing to a completed whole-graph run");
        if (comparison != null)
        {
            comparison = Resolved(comparison);
            CheckIncrementalComparison(comparison, projects, workspaceLayout);
        }
        Require(projects >= 5 && (!locked || projects == 73 && Directory.Exists(feed)),
            "Expected at least five projects or --projects 73 with a local --feed");
        string[] extra = [.. options.Values("bazel-option")];
        string folder = options.Paths(1)[0];
        Fresh(folder);
        folder = Resolved(folder);
        string root = Combine(folder, "workspace");
        int branches = (int)Math.Sqrt(projects - 1);
        int leaves = projects - 1 - branches;
        int[] sizes = [.. Enumerable.Range(0, branches).Select(i => leaves / branches + (i < leaves % branches ? 1 : 0))];
        Generate(root, sizes, locked ? 64 : 0, Rules, incrementalPrefix: projectPrefix);
        if (locked) LockFanout(root, GetFullPath(feed!), null, projectPrefix);
        else Executable(Combine(root, projectPrefix), false);
        Write(Combine(root, "mappings.json"), Mappings(true, null));
        var (targets, editedBranch) = grouped ? IncrementalGroups(root, sizes, locked, projectPrefix, entryLayoutOnly) : (WholeIncrementalGraph(root, locked, projectPrefix), null);
        using var server = Interactive(Python, Host, "cache", Combine(folder, "cache"));
        try { MeasureIncremental(root, folder, server, projects, leaves + 2 * branches, targets, comparison, editedBranch, extra, warmNoops, workspaceLayout); }
        finally { Close(server); }
    }

    private static string IncrementalPrefix(string workspaceLayout) => workspaceLayout == "nested" ? "src/" : "";

    private static void CheckIncrementalComparison(string comparison, int projects, string workspaceLayout)
    {
        var seed = Read(Combine(comparison, "seed.summary.json"));
        Require(((string?)seed["workspaceLayout"] ?? "flat") == workspaceLayout,
            "Whole-graph comparison must have the same workspace layout (legacy summaries use flat)");
        Require((int)seed["projects"]! == projects, "Whole-graph comparison must have the same project count");
    }

    private static string[] WholeIncrementalGraph(string root, bool locked, string projectPrefix)
    {
        File.WriteAllText(Combine(root, "BUILD.bazel"), $$"""
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph")
            load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")

            SOURCES = ["global.json"] + glob(["{{projectPrefix}}*/*.cs", "{{projectPrefix}}*/*.csproj", "{{projectPrefix}}*/*.bin", "{{projectPrefix}}*/packages.lock.json"], allow_empty=True)
            msbuild_sync(name="contract", projects=["{{projectPrefix + Entry}}"], srcs=SOURCES, mappings="mappings.json", contract_only=True{{(locked ? ", package_lock=\"@nuget//:packages\"" : "")}})
            msbuild_graph(name="graph", srcs=SOURCES, contract=":contract", managed_sdk=True, profile_build=True{{(locked ? ", package_lock=\"@nuget//:packages\"" : "")}})
            """);
        return ["//:graph"];
    }

    private static (string[] Targets, string EditedBranch) IncrementalGroups(string root, int[] sizes, bool locked, string projectPrefix, bool entryLayoutOnly = false)
    {
        var groups = Groups(sizes, projectPrefix);
        string leaf = projectPrefix + Project("Leaf1");
        string leafBranch = groups.Single(group => group.Value.Contains(leaf)).Key;
        groups[leafBranch].Remove(leaf);
        groups.Add("leaf1", [leaf]);
        string[] branches = [.. Enumerable.Range(0, sizes.Length).Select(i => $"branch{i}")];
        using var build = File.CreateText(Combine(root, "BUILD.bazel"));
        build.WriteLine("""
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph", "msbuild_graph_layout", "msbuild_group_contract", "msbuild_project_group")
            load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")
            """);
        // The original payloads are EmbeddedResources. Package-free Sync must
        // use content inputs for these projects and retain the original mappings.
        string preparation = locked ? "package_lock=\"@nuget//:packages\", infer_references=True" : "package_build=False";
        build.WriteLine($"""
            msbuild_sync(name="contract", group=":entry", contract_only=True, mappings="mappings.json", {preparation})
            """);
        foreach (var (name, owned) in groups)
        {
            string[] dependencies = name switch
            {
                "entry" => branches,
                var branch when branch == leafBranch => ["shared", "leaf1"],
                "shared" or "leaf1" => [],
                _ => ["shared"]
            };
            var sources = from project in owned
                          from pattern in new[] { "*.cs", "*.csproj", "*.bin", "packages.lock.json" }
                          select project[..project.LastIndexOf('/')] + "/" + pattern;
            build.WriteLine($$"""
                msbuild_project_group(name="{{name}}", projects={{Literal(owned)}}, framework="net11.0",
                    srcs=glob({{Literal(sources)}}, allow_empty=True), shared_srcs=["global.json"],
                    deps={{Literal(dependencies.Select(d => ":" + d))}}, executable_projects={{Literal(name == "entry" ? new[] { projectPrefix + Entry } : [])}})
                msbuild_group_contract(name="{{name}}_contract", sync=":contract", group=":{{name}}")
                msbuild_graph(name="{{name}}_build", contract=":{{name}}_contract", external_projects={{Literal(dependencies.Select(d => ":" + d + "_build"))}},
                    managed_sdk=True, profile_build=True, split_outputs=True, cache_restore=True, linux_stable_paths=False{{(entryLayoutOnly ? ", output_layouts=" + Literal(name == "entry" ? new[] { projectPrefix + Entry } : []) : "")}})
                """);
        }
        build.WriteLine($"""msbuild_graph_layout(name="delivery", graph=":entry_build", project="{projectPrefix + Entry}")""");
        return (["//:delivery", .. groups.Keys.Select(name => $"//:{name}_build")], leafBranch + "_build");
    }

    private void MeasureIncremental(string root, string folder, Process server, int projects, int expected,
        string[] targets, string? comparison, string? editedBranch, string[] extra, int warmNoops, string workspaceLayout)
    {
        bool grouped = comparison != null;
        string projectPrefix = IncrementalPrefix(workspaceLayout), entryBin = projectPrefix + EntryBin;
        string url = $"http://127.0.0.1:{int.Parse(Receive(server))}";
        string source = Inside(root, projectPrefix + "Leaf1/Code.cs");
        string added = Inside(root, projectPrefix + "Leaf1/Added.cs");
        byte[] original = File.ReadAllBytes(source);
        JsonNode? control = null;
        try
        {
            foreach (string name in new[] { "seed", "noop", "recovery", "body", "membership" })
            {
                bool seed = name == "seed", recovery = name == "recovery", noop = name == "noop", readOnly = recovery || noop;
                if (name == "body") Edit(source, "=> 1;", "=> 42;");
                if (name == "membership")
                {
                    File.WriteAllBytes(source, original);
                    File.WriteAllText(added, "internal sealed class Added { }\n");
                }
                Phase(server, readOnly);
                string basePath = Combine(folder, seed || noop ? "producer" : "consumer");
                string trace = Combine(folder, name + ".actions.json");
                string log = Combine(folder, name + ".log");
                string measurement = Combine(folder, name + ".memory.json");
                string[] startup = ["--nosystem_rc", "--nohome_rc", "--noworkspace_rc", "--output_base=" + basePath];
                string[] build = [
                    "build", .. targets, "--jobs=2", "--local_resources=cpu=2", "--@rules_msbuild//msbuild:single_node",
                    "--@rules_msbuild//msbuild:sync_profile", grouped ? "--output_groups=+diagnostics" : "--output_groups=+workspace,+diagnostics",
                    "--disk_cache=", "--remote_cache=" + url,
                    "--remote_cache_async=false", "--remote_download_outputs=all", "--remote_upload_local_results=" + (readOnly ? "false" : "true")];
                string[] args = ["--batch", .. startup, .. build, "--execution_log_json_file=" + trace, .. extra];
                Write(Combine(folder, name + ".command.json"), new { cwd = root, executable = Bazel, args });
                var result = Run(root, [Host, "measure", measurement, Bazel, .. args], log, executable: Python);
                var memory = Read(measurement);
                var cache = Phase(server, readOnly);
                var actions = RecoveryTools.ExecutionLog(trace, [], ["mnemonic", "cacheHit", "targetLabel", "listedOutputs"]).ToArray();
                var actionCounts = actions.GroupBy(a => (string)a["mnemonic"]!).ToDictionary(g => g.Key,
                    g => new { executed = g.Count(a => (bool?)a["cacheHit"] != true), hits = g.Count(a => (bool?)a["cacheHit"] == true) });
                var executed = actions.Where(a => (bool?)a["cacheHit"] != true).ToArray();
                var graphBuilds = executed.Where(a => (string?)a["mnemonic"] == "MSBuildGraph").ToDictionary(
                    action => ((string)action["targetLabel"]!)["//:".Length..], action => ReadBuildReport(root, folder, name, action, grouped));
                string output = Combine(root, grouped ? "bazel-bin/delivery.layout" : "bazel-bin/graph.graph/workspace");
                var snapshot = IncrementalOutputs(output);
                control ??= snapshot;
                Write(Combine(folder, name + ".outputs.json"), snapshot);
                var app = Run(root, [Combine(output, (grouped ? "" : entryBin) + "Entry.dll")],
                    Combine(folder, name + ".app.log"), success: null, executable: Dotnet);
                string value = app.Output.Trim();
                int compile = graphBuilds.Values.Sum();
                var syncLines = ExecutedSyncLines(result.Lines, executed).ToArray();
                var syncProfile = ProfileRows(syncLines, "PROJECT_SYNC_PROFILE ");
                var syncEvaluation = ProfileRows(syncLines, "PROJECT_SYNC_EVALUATION ");
                int syncCompilerTasks = syncEvaluation.Sum(row => (int)row["compilations"]!);
                var summary = new
                {
                    @case = name, projects, workspaceLayout, wallSeconds = memory[0], commandMaxRssBytes = memory[1], processTree = memory[2],
                    actionCounts, spawns = actions.Length, compilerTasks = compile, cache, files = snapshot.AsObject().Count, value,
                    appExitCode = app.Status,
                    graphBuilds, syncCompilerTasks, totalCompilerTasks = compile + syncCompilerTasks,
                    syncProfile, syncEvaluation
                };
                Write(Combine(folder, name + ".summary.json"), summary);
                Print(new { @case = name, summary.wallSeconds, summary.spawns, summary.compilerTasks });
                Require(syncProfile.Count(row => (string?)row["phase"] == "sync-total") ==
                    executed.Count(action => (string?)action["mnemonic"] == "MSBuildSyncPrepare"), "Missing executed Sync profile records");
                if (comparison != null) MatchEntryLayout(comparison, name, snapshot.AsObject(), entryBin);
                Require(app.Status == 0 && value == (expected + (name == "body" ? 41 : 0)).ToString(), "Unexpected application output: " + app.Log);
                if (seed) Require(compile == projects, "Incomplete seed compilation");
                if (noop) Require(actions.Length == 0, "Unexpected no-op spawns");
                if (recovery) Require(executed.Length == 0 && (int)cache["uploads"]! == 0 &&
                    actionCounts.TryGetValue("MSBuildSyncPrepare", out var sync) && sync.hits > 0 && sync.executed == 0 &&
                    actionCounts.TryGetValue("MSBuildGraph", out var graph) && graph.hits > 0, "Expected cached Sync and Build");
                if (readOnly) Require(JsonNode.DeepEquals(control, snapshot), "Recovered outputs differ: " + name);
                if (grouped)
                {
                    Require(syncCompilerTasks == 0, "Grouped Sync compiled projects: " + name);
                    if (name == "body") Require(compile == 1 && graphBuilds.ContainsKey("leaf1_build"), "Expected only the edited leaf to compile");
                    if (name == "membership") Require(compile >= 1 && graphBuilds.ContainsKey("leaf1_build") &&
                        !graphBuilds.Keys.Any(target => target is "shared_build" ||
                            target.StartsWith("branch", StringComparison.Ordinal) && target != editedBranch),
                        "Membership edit failed to compile the leaf or recompiled an unrelated group");
                }
                if (noop && warmNoops > 0)
                    MeasureWarmNoops(root, folder, basePath, startup, build, extra, output, snapshot, warmNoops, workspaceLayout);
            }
        }
        finally
        {
            File.WriteAllBytes(source, original);
            File.Delete(added);
        }
    }

    private void MeasureWarmNoops(string root, string folder, string basePath, string[] startup, string[] build,
        string[] extra, string output, JsonNode control, int count, string workspaceLayout)
    {
        string pidFile = Combine(basePath, "server", "server.pid.txt");
        double[] wallSeconds = new double[count];
        int serverPid;
        try
        {
            Sample("warm-noop-warmup");
            serverPid = int.Parse(File.ReadAllText(pidFile));
            for (int i = 0; i < count; i++)
            {
                string name = $"warm-noop-{i + 1:D3}";
                wallSeconds[i] = Sample(name);
                Require(int.Parse(File.ReadAllText(pidFile)) == serverPid, "Bazel server restarted during " + name);
            }
        }
        finally
        {
            Run(root, [.. startup, "shutdown"], Combine(folder, "warm-noop-shutdown.log"), executable: Bazel);
        }
        double[] sorted = [.. wallSeconds.Order()];
        var summary = new
        {
            @case = "warm-noop", workspaceLayout, wallSeconds, serverPid, spawns = 0, files = control.AsObject().Count,
            medianSeconds = (sorted[(count - 1) / 2] + sorted[count / 2]) / 2,
            p95Seconds = sorted[(int)Math.Ceiling(count * 0.95) - 1]
        };
        Write(Combine(folder, "warm-noop.summary.json"), summary);
        Print(summary);

        double Sample(string name)
        {
            string trace = Combine(folder, name + ".actions.json");
            string log = Combine(folder, name + ".log");
            string[] args = [.. startup, .. build, "--execution_log_json_file=" + trace, .. extra];
            Write(Combine(folder, name + ".command.json"), new { cwd = root, executable = Bazel, args });
            // Invoke the server client directly to omit the batch mode override and process sampler.
            long start = Stopwatch.GetTimestamp();
            var result = Run(root, args, success: null, executable: Bazel);
            double elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
            File.WriteAllText(log, result.Log);
            Require(result.Status == 0, $"Bazel exited {result.Status} during {name}. See {log}");
            Require(File.Exists(trace), "Missing execution log for " + name);
            Require(!RecoveryTools.ExecutionLog(trace, [], []).Any(), "Unexpected spawns in " + name);
            Require(JsonNode.DeepEquals(control, IncrementalOutputs(output)), "Outputs differ in " + name);
            return elapsed;
        }
    }

    private static JsonNode IncrementalOutputs(string output) =>
        JsonSerializer.SerializeToNode(Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories)
            .ToDictionary(path => GetRelativePath(output, path), path => OperatingSystem.IsWindows()
                ? throw new PlatformNotSupportedException("Unix mode comparisons require a POSIX host")
                : new { sha256 = Digest(path), mode = (int)File.GetUnixFileMode(path) }))!;

    private static int ReadBuildReport(string root, string folder, string phase, JsonObject action, bool grouped)
    {
        string report = action["listedOutputs"]!.AsArray().Select(path => (string)path!)
            .Single(path => path.EndsWith("/report.json", StringComparison.Ordinal));
        string path = Combine(root, report);
        string target = GetFileName(GetDirectoryName(path)!).Replace(".graph", "", StringComparison.Ordinal);
        File.Copy(path, Combine(folder, phase + (grouped ? "." + target : "") + ".graph.json"));
        return (int)Read(path)["compilerTasks"]!;
    }

    private static void MatchEntryLayout(string comparison, string phase, JsonObject snapshot, string entryBin)
    {
        var whole = Read(Combine(comparison, phase + ".outputs.json")).AsObject();
        var entry = whole.Where(row => row.Key.StartsWith(entryBin, StringComparison.Ordinal))
            .ToDictionary(row => row.Key[entryBin.Length..], row => row.Value);
        var differences = entry.Keys.Union(snapshot.Select(row => row.Key), StringComparer.Ordinal)
            .Where(key => !entry.TryGetValue(key, out var value) || !JsonNode.DeepEquals(value, snapshot[key])).ToArray();
        Require(entry.Count > 0 && differences.Length == 0,
            $"Grouped Entry layout differs in {phase} ({differences.Length} paths): {string.Join(", ", differences.Take(10))}");
    }

    private static IEnumerable<string> ExecutedSyncLines(string[] lines, JsonObject[] executed)
    {
        var headings = new HashSet<string>(StringComparer.Ordinal);
        foreach (var action in executed.Where(a => (string?)a["mnemonic"] == "MSBuildSyncPrepare"))
        {
            string path = (string)action["listedOutputs"]!.AsArray()[0]!;
            string directory = GetDirectoryName(path)!;
            string heading = directory.Contains(".sync-groups/", StringComparison.Ordinal)
                ? "Qualifying MSBuild group " + GetFileName(directory)
                : "Qualifying declared MSBuild graph @@" + (string)action["targetLabel"]!;
            headings.Add("INFO: From " + heading + ":");
        }
        bool active = false;
        foreach (string line in lines)
        {
            if (line.StartsWith("INFO: From ", StringComparison.Ordinal)) active = headings.Contains(line);
            if (active) yield return line;
        }
    }

    private static JsonNode[] ProfileRows(string[] lines, string prefix) =>
        [.. lines.Where(line => line.StartsWith(prefix, StringComparison.Ordinal)).Select(line => JsonNode.Parse(line[prefix.Length..])!)];
}
