internal sealed partial class Qualification
{
    private void Incremental(Options options)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Incremental controls require a POSIX host");
        int projects = options.Positive("projects") ?? 1000;
        var feed = options.Value("feed");
        bool locked = feed != null;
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
        Generate(root, sizes, locked ? 64 : 0, Rules);
        if (locked) LockFanout(root, GetFullPath(feed!), null);
        else Executable(root, false);
        File.Delete(Combine(root, "contract.json"));
        Write(Combine(root, "mappings.json"), Mappings(true, null));
        File.WriteAllText(Combine(root, "BUILD.bazel"), $$"""
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph")
            load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")

            SOURCES = ["global.json"] + glob(["*/*.cs", "*/*.csproj", "*/*.bin", "*/packages.lock.json"], allow_empty=True)
            msbuild_sync(name="contract", projects=["{{Entry}}"], srcs=SOURCES, mappings="mappings.json", contract_only=True{{(locked ? ", package_lock=\"@nuget//:packages\"" : "")}})
            msbuild_graph(name="graph", srcs=SOURCES, contract=":contract", managed_sdk=True, profile_build=True{{(locked ? ", package_lock=\"@nuget//:packages\"" : "")}})
            """);
        using var server = Interactive(Python, Host, "cache", Combine(folder, "cache"));
        try { MeasureIncremental(root, folder, server, projects, leaves + 2 * branches, extra); }
        finally { Close(server); }
    }

    private void MeasureIncremental(string root, string folder, Process server, int projects, int expected, string[] extra)
    {
        string url = $"http://127.0.0.1:{int.Parse(Receive(server))}";
        string source = Inside(root, "Leaf1/Code.cs");
        string added = Inside(root, "Leaf1/Added.cs");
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
                string[] args = ["--batch", "--nosystem_rc", "--nohome_rc", "--noworkspace_rc", "--output_base=" + basePath,
                    "build", "//:graph", "--jobs=2", "--local_resources=cpu=2", "--@rules_msbuild//msbuild:single_node",
                    "--@rules_msbuild//msbuild:sync_profile", "--output_groups=+workspace,+diagnostics", "--disk_cache=", "--remote_cache=" + url,
                    "--remote_cache_async=false", "--remote_download_outputs=all", "--remote_upload_local_results=" + (readOnly ? "false" : "true"),
                    "--execution_log_json_file=" + trace, .. extra];
                Write(Combine(folder, name + ".command.json"), new { cwd = root, executable = Bazel, args });
                var result = Run(root, [Host, "measure", measurement, Bazel, .. args], log, executable: Python);
                var memory = Read(measurement);
                var cache = Phase(server, readOnly);
                var actions = RecoveryTools.ExecutionLog(trace, [], ["mnemonic", "cacheHit", "runner"]).ToArray();
                var actionCounts = actions.GroupBy(a => (string)a["mnemonic"]!).ToDictionary(g => g.Key,
                    g => new { executed = g.Count(a => (bool?)a["cacheHit"] != true), hits = g.Count(a => (bool?)a["cacheHit"] == true) });
                bool built = actions.Any(a => (string?)a["mnemonic"] == "MSBuildGraph" && (bool?)a["cacheHit"] != true);
                string output = Combine(root, "bazel-bin/graph.graph");
                JsonNode? build = built ? Read(Combine(output, "report.json")) : null;
                if (build != null) File.Copy(Combine(output, "report.json"), Combine(folder, name + ".graph.json"));
                string workspace = Combine(output, "workspace");
                var snapshot = JsonSerializer.SerializeToNode(Directory.EnumerateFiles(workspace, "*", SearchOption.AllDirectories)
                    .ToDictionary(path => GetRelativePath(workspace, path), path => OperatingSystem.IsWindows()
                        ? throw new PlatformNotSupportedException("Unix mode comparisons require a POSIX host")
                        : new { sha256 = Digest(path), mode = (int)File.GetUnixFileMode(path) }))!;
                control ??= snapshot;
                Write(Combine(folder, name + ".outputs.json"), snapshot);
                string value = Dot(root, Combine(workspace, "Entry/bin/Release/net11.0/Entry.dll"));
                int compile = (int?)build?["compilerTasks"] ?? 0;
                var summary = new
                {
                    @case = name, projects, wallSeconds = memory[0], commandMaxRssBytes = memory[1], processTree = memory[2],
                    actionCounts, spawns = actions.Length, compilerTasks = compile, cache, files = snapshot.AsObject().Count, value,
                    syncProfile = ProfileRows(result.Lines, "PROJECT_SYNC_PROFILE "),
                    syncEvaluation = ProfileRows(result.Lines, "PROJECT_SYNC_EVALUATION ")
                };
                Write(Combine(folder, name + ".summary.json"), summary);
                Print(new { @case = name, summary.wallSeconds, summary.spawns, summary.compilerTasks });
                Require(value == (expected + (name == "body" ? 41 : 0)).ToString(), "Unexpected application output: " + value);
                if (seed) Require(compile == projects, "Incomplete seed compilation");
                if (noop) Require(actions.Length == 0, "Unexpected no-op spawns");
                if (recovery) Require(!built && (int)cache["uploads"]! == 0 &&
                    actionCounts.TryGetValue("MSBuildSyncPrepare", out var sync) && sync.hits > 0 && sync.executed == 0 &&
                    actionCounts.TryGetValue("MSBuildGraph", out var graph) && graph.hits > 0, "Expected cached Sync and Build");
                if (readOnly) Require(JsonNode.DeepEquals(control, snapshot), "Recovered outputs differ: " + name);
            }
        }
        finally
        {
            File.WriteAllBytes(source, original);
            File.Delete(added);
        }
    }

    private static JsonNode[] ProfileRows(string[] lines, string prefix) =>
        [.. lines.Where(line => line.StartsWith(prefix, StringComparison.Ordinal)).Select(line => JsonNode.Parse(line[prefix.Length..])!)];
}
