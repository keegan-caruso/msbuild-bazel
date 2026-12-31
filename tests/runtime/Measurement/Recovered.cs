using System.Net;

internal static partial class Measurement
{
    static void Preflight(string url)
    {
        using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
        try
        {
            using var result = http.GetAsync(url.TrimEnd('/') + "/ac/" + new string('0', 64), HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
            Require(result.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound, $"HTTP cache returned {result.StatusCode}, refusing a local fallback");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            throw new InvalidDataException("HTTP cache unreachable, refusing a local fallback", e);
        }
    }
    static (int Executed, int Remote, int Local) Counts(JsonNode[] tests, string policy, bool requireRemote)
    {
        int remote = 0, local = 0;
        foreach (var item in tests)
        {
            var test = item["testResult"]!;
            Require((string?)test["status"] == "PASSED", "Test failed");
            if ((bool?)test["executionInfo"]?["cachedRemotely"] == true) remote++;
            else if ((bool?)test["cachedLocally"] == true) local++;
        }
        Require(policy != "no" || remote + local == 0, "Correctness controls must execute actual tests");
        Require(!requireRemote || remote == tests.Length, "Expected remote recovery of every test result");
        return (tests.Length - remote - local, remote, local);
    }
    static string RunnerDigest(string root)
    {
        var output = new DirectoryInfo(Directory.ResolveLinkTarget(Combine(root, "bazel-bin"), true)!.FullName).Parent!.Parent!.FullName;
        return Directory.GetDirectories(output).Select(dir => Combine(dir, "bin/graph_runner.runner/GraphBuild.dll"))
            .Where(File.Exists).Select(Digest).Distinct().Single();
    }
    static bool Remote(JsonObject row) => Hit(row) && (string?)row["runner"] == "remote cache hit";

    static void Recovered(string[] args)
    {
        var root = GetFullPath(args[0]);
        var results = GetFullPath(args[1]);
        var options = new ParsedOptions(args.Skip(2), "--demo --body-edit --api-edit --require-test-recovery --discard-output-base",
            "--output-base --cache-url --phase --seed-report --initial-edit --edit-token --test-cache --download-outputs --host-space-path");
        var phase = options["--phase"];
        var consumer = phase == "consumer";
        var demo = options.Has("--demo");
        var bind = options["--host-space-path"];
        var url = options["--cache-url"];
        var policy = options.Get("--test-cache") ?? "no";
        var download = options.Get("--download-outputs") ?? (demo ? "toplevel" : "all");
        var discard = options.Has("--discard-output-base");
        var requireHits = options.Has("--require-test-recovery");
        var kind = options.Get("--initial-edit") ?? (options.Has("--body-edit") ? "body" : options.Has("--api-edit") ? "api" : null);
        string? token = options.Get("--edit-token") ?? (kind == null ? null : Guid.NewGuid().ToString("N"));
        Require(phase is "consumer" or "producer" && consumer == options.Has("--seed-report") && (!demo || consumer), "Invalid recovery phase");
        Require(new[] { "--body-edit", "--api-edit", "--initial-edit" }.Count(options.Has) <= 1 &&
            (kind == null ? token == null : demo && (kind is "body" or "api")), "Invalid edit");
        Require(policy is "yes" or "no" && (!requireHits || demo && kind == null && policy == "yes"), "Invalid test policy");
        Require((download == "all" || demo && download == "toplevel") && (!discard || demo), "Invalid output policy");
        var output = options["--output-base"];
        Require(IsPathFullyQualified(output) && !Path.Exists(output), "Expected a fresh absolute output base");
        output = GetFullPath(output);
        Separate(root, output, results);
        Preflight(url);
        Fresh(results);
        var contractFile = Combine(root, "graph.generated.json");
        var contract = Read(contractFile);
        var nodes = contract["Projects"]!.AsObject().Sum(p => p.Value!["Configurations"]!.AsArray().Count);
        var suites = Read(Combine(root, "suite.json"))["tests"]!.AsArray();
        var app = Read(Combine(root, "application.json"));
        var targets = suites.Select(t => (string)t!["target"]!).Append("//:app_test").Distinct().Order(StringComparer.Ordinal).ToArray();
        Require(nodes == 543 && suites.Count == 8 && targets.Length == 9, "Unexpected graph or suites");
        var seed = consumer ? Read(options["--seed-report"]) : null;
        var machine = Dns.GetHostName();
        var contractHash = Digest(contractFile);
        if (seed != null) Require((string?)seed["machine"] != machine && (string?)seed["workspace"] != root &&
            (string?)seed["contractSha256"] == contractHash, "Independent matching producer required");
        var generated = Combine(root, "graph.generated.bzl");
        var original = File.ReadAllText(generated);
        var marker = Combine(root, "suite-recovery-request.txt");
        var action = original.IndexOf("    msbuild_graph_generated(\n", StringComparison.Ordinal);
        var offset = original.IndexOf("        srcs = [", action, StringComparison.Ordinal);
        Require(!Path.Exists(marker) && !original.Contains(GetFileName(marker)) && offset >= 0, "Unexpected recovery marker or graph");
        var mutation = Mutation;
        var saved = kind == null ? [] : Originals(root, mutation, kind == "api");
        var changes = kind == null ? [] : EditedSources(saved, mutation, kind, token!);
        List<string> switches = ["--jobs=1", "--strategy=MSBuildGraph=linux-sandbox", "--local_test_jobs=1", "--disk_cache=",
            "--remote_cache=" + url, "--remote_cache_async=false", "--remote_download_outputs=" + download,
            "--remote_upload_local_results=" + (consumer ? "false" : "true"), "--cache_test_results=" + policy, "--test_output=errors",
            "--lockfile_mode=error", "--spawn_strategy=linux-sandbox", "--strategy=RuntimeNative=local"];
        if (Environment.GetEnvironmentVariable("RULES_MSBUILD_TEST_REPOSITORY_CACHE") is { Length: > 0 } cache)
            switches.Add("--repository_cache=" + cache);
        void Invoke(string log, params string[] argv) => Run(BazelRunner.Command(Repo, root,
            ["--nosystem_rc", "--nohome_rc", "--noworkspace_rc", "--output_base=" + output, .. argv]), Combine(results, log + ".log"), 14400);
        var rows = new List<JsonObject>();
        var workspace = Combine(root, "bazel-bin/graph.graph/workspace");
        void Measure(string label, bool whole = false)
        {
            bool edit = label is "body" or "api";
            Trim(results, bind, demo && !whole ? 4 : 12);
            var events = Combine(results, label + ".bep");
            var execution = Combine(results, label + ".execution.json");
            var start = Stopwatch.GetTimestamp();
            double? build = null;
            JsonObject[]? spawns = null;
            JsonObject[] actions = [];
            if (demo)
            {
                Console.WriteLine(whole ? "Recovering the runtime graph..." : $"Building a Pipelines {label} edit...");
                var trace = Combine(results, label + "-build.execution.json");
                Invoke(label + "-build", ["build", .. targets, .. switches, "--execution_log_json_file=" + trace]);
                build = Seconds(start);
                spawns = GraphActions(trace).ToArray();
                actions = spawns.Where(a => (string?)a["mnemonic"] is "MSBuildGraph" or "MSBuildGraphRestore" or "RuntimeNative").ToArray();
                Require(actions.Length > 0, "No graph actions");
                if (whole) Require(actions.All(Remote) && actions.Count(a => (string?)a["mnemonic"] == "RuntimeNative") == 5 &&
                    spawns.All(Hit), "Demo requires complete remote build recovery");
                else Require(!actions.Any(a => (string?)a["mnemonic"] == "MSBuildGraphRestore" && !Hit(a)), "Restore unexpectedly ran");
                Write(Combine(results, label + "-build-actions.json"), actions);
                File.Delete(trace);
                if (download == "all") Require(RunnerDigest(root) == (string?)seed!["runnerSha256"], "Runner bytes differ");
                Console.WriteLine($"Build completed in {build:F2}s. Testing nine targets (cache={policy})...");
            }
            var testStart = Stopwatch.GetTimestamp();
            Invoke(label, ["test", .. targets, .. switches, "--build_event_json_file=" + events, "--execution_log_json_file=" + execution]);
            var elapsed = Seconds(start);
            var testing = Seconds(testStart);
            double audit = 0;
            if (download != "all")
            {
                var auditStart = Stopwatch.GetTimestamp();
                var trace = Combine(results, label + "-audit.execution.json");
                var producers = app["native"]!.AsObject().Select(p => "//" + p.Value!["producer"] + ":runtime").Append("//:graph").Distinct().Order(StringComparer.Ordinal);
                Invoke(label + "-audit", ["build", .. producers, .. switches, "--output_groups=+runner", "--execution_log_json_file=" + trace]);
                audit = Seconds(auditStart);
                Require(GraphActions(trace).All(Hit), "Audit executed build work");
                File.Delete(trace);
            }
            var verifying = Stopwatch.GetTimestamp();
            var tests = File.ReadLines(events).Select(l => JsonNode.Parse(l)!).Where(n => n["testResult"] != null).ToArray();
            static string Target(JsonNode n) => (string)n["id"]!["testResult"]!["label"]!;
            Require(tests.Length == 9 && tests.Select(Target).ToHashSet().SetEquals(targets), "Expected nine test results");
            var counts = Counts(tests, policy, requireHits);
            Require(!edit || counts.Executed > 0, "Edit did not invalidate tests");
            var report = Read(Combine(root, "bazel-bin/graph.graph/report.json"));
            var runner = RunnerDigest(root);
            if (seed != null) Require(runner == (string?)seed["runnerSha256"], "Producer and consumer runner bytes differ");
            if (!demo) actions = GraphActions(execution, "MSBuildGraph", "MSBuildGraphRestore").ToArray();
            Write(Combine(results, label + "-actions.json"), actions);
            var main = actions.First(a => (string?)a["mnemonic"] == "MSBuildGraph" &&
                a["listedOutputs"]!.AsArray().Any(n => ((string)n!).EndsWith("/graph.graph")));
            if (consumer) Require(Hit(main) == whole, "Unexpected graph hit");
            if (whole) Require(Remote(main) && actions.Any(a => (string?)a["mnemonic"] == "MSBuildGraphRestore" &&
                (string?)a["targetLabel"] == "//:graph_restore" && Remote(a)), "Missing remote restore or graph");
            Require((int)report["evaluatedProjects"]! == nodes, "Incorrect evaluated project count");
            var files = Products.Capture(workspace, contract, false);
            var (signatures, outcomes, observations) = Audit(suites, Combine(root, "bazel-testlogs"), Expected(app, workspace, root, null), false);
            if (seed != null)
            {
                Require(JsonNode.DeepEquals(signatures, seed["signatures"]), "Recovered test outcomes differ");
                var before = seed["files"]!.AsObject();
                bool Same(string key) => JsonNode.DeepEquals(files[(string)mutation[key]!], before[(string)mutation[key]!]);
                if (edit) Require(files.Count == before.Count && files.All(p => before.ContainsKey(p.Key)) &&
                    !Same("implDll") && Same("refDll") == (label == "body"), "Unexpected implementation/reference changes");
                else Require(JsonNode.DeepEquals(files, before), "Recovered products differ");
            }
            var row = Node(new
            {
                @case = label, seconds = Seconds(start), commandSeconds = elapsed, downloadOutputs = download, auditDownloadSeconds = audit,
                buildAndTestSeconds = build + testing ?? elapsed, interphaseCheckSeconds = elapsed - build - testing ?? 0,
                editToken = edit ? token : null, sourceEdits = changes.Keys.Where(_ => edit).ToDictionary(n => n, n => Digest(Combine(root, n))),
                buildSeconds = build, testCommandSeconds = testing, verificationSeconds = Seconds(verifying), buildSpawns = spawns?.Length,
                executedBuildMnemonics = spawns?.Where(a => !Hit(a)).Select(a => (string)a["mnemonic"]!).Distinct().Order(StringComparer.Ordinal),
                testDurationsSeconds = tests.ToDictionary(Target, t => long.Parse(t["testResult"]!["testAttemptDurationMillis"]!.ToString()) / 1000d),
                machine, workspace = root, contractSha256 = contractHash, runnerSha256 = runner,
                restoreExecutions = actions.Count(a => (string?)a["mnemonic"] == "MSBuildGraphRestore" && !Hit(a)),
                testCachePolicy = policy, executedTests = counts.Executed, remoteTestHits = counts.Remote, localTestHits = counts.Local,
                outcomes, runtimeObservations = observations, wholeActionHit = Hit(main), reportOrigin = Hit(main) ? "producer-cache" : "executed",
                evaluatedProjects = nodes, files, signatures
            }).AsObject();
            rows.Add(row);
            Write(Combine(results, "summary.json"), rows);
            if (!consumer) Write(Combine(results, "seed.json"), row);
            File.Delete(execution);
            Console.WriteLine($"PASS: {counts.Executed} executed / {counts.Remote} remote / {counts.Local} local. {outcomes["passed"]:N0} passed / {outcomes["skipped"]} skipped.");
            Console.WriteLine(JsonSerializer.Serialize(row.Where(p => p.Key is not ("files" or "signatures")).ToDictionary()));
        }
        bool completed = false;
        try
        {
            File.WriteAllText(generated, original.Insert(offset + "        srcs = [".Length, "\"suite-recovery-request.txt\","));
            File.WriteAllText(marker, "suite-recovery-seed");
            if (!options.Has("--initial-edit")) Measure(consumer ? "whole-recovery" : "seed", consumer);
            if (kind != null)
            {
                try { Apply(root, changes); Measure(kind); }
                finally { Apply(root, saved); }
                Invoke("restore-original", ["build", "//:graph", .. targets, .. switches]);
                foreach (var key in new[] { "implDll", "refDll" })
                {
                    var name = (string)mutation[key]!;
                    Require(Digest(Combine(workspace, name)) == (string?)seed!["files"]![name]!["sha256"], name);
                }
            }
            if (consumer && !demo) { File.WriteAllText(marker, Guid.NewGuid().ToString("N")); Measure("graph-rebuild"); }
            completed = true;
        }
        finally
        {
            File.WriteAllText(generated, original);
            File.Delete(marker);
            Invoke("shutdown", "shutdown");
            if (completed && discard)
            {
                Require(new DirectoryInfo(output).LinkTarget == null, "Unexpected output base symlink");
                Directory.Delete(output, true);
                Trim(results);
            }
        }
    }
}
