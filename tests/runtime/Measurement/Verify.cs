internal static partial class Measurement
{
    static void Verify(string root, string previous, string results)
    {
        var contract = Read(Combine(root, "graph.generated.json"));
        Products.Validate(contract, previous);
        var graph = Products.Capture(Combine(root, "bazel-bin/graph.graph/workspace"), contract);
        var raw = Combine(previous, "raw-workspace");
        var products = Products.Capture(raw, contract);
        Require(graph.Count != 0 && graph.Count == products.Count &&
            graph.All(p => (string?)p.Value!["sha256"] == (string?)products[p.Key]?["sha256"]), "Compiled products differ");
        Fresh(results);
        var suite = Read(Combine(root, "suite.json"));
        var app = Read(Combine(root, "application.json"));
        var host = Combine(results, "host");
        var runner = Combine(results, "runner");
        CopyTree(Combine(root, "bazel-bin", (string)suite["host"]!), host);
        Publish(app, raw, host, true);
        var expected = Expected(app, raw, root, host);
        ZipFile.ExtractToDirectory(Combine(root, "suite-runner/vstest.nupkg"), runner);
        List<object> rows = [];
        int? wrong = null;
        foreach (var selection in suite["tests"]?.AsArray() ?? new JsonArray(suite))
        {
            var label = ((string)selection!["target"]!)[3..];
            var evidence = Fresh(Combine(results, label));
            var directory = Combine(raw, (string)selection["directory"]!);
            var settings = Settings(selection, directory, evidence, root);
            var command = Command(directory, VSTest(host, runner, directory, selection, settings, Combine(evidence, "trx")));
            command.Environment["TEST_UNDECLARED_OUTPUTS_DIR"] = Combine(evidence, "proof");
            var start = Stopwatch.GetTimestamp();
            Run(command, Combine(evidence, "raw-tests.log"), 1800);
            var seconds = Seconds(start);
            var control = Cases(Combine(evidence, "trx/results.trx"));
            var logs = Combine(root, "bazel-testlogs", label);
            var cases = Cases(Combine(logs, "test.xml"));
            Require(cases.Length > 0 && Signature(cases) == Signature(control) && !cases.Any(c => c.Outcome == "failed"), label);
            var proofs = Proofs(Combine(logs, "test.outputs"));
            static JsonNode Entries(JsonObject[] observations) => Node(observations.CountBy(p => (string)p["entry"]!).ToDictionary());
            var entries = Entries(proofs);
            var direct = Proofs(Combine(evidence, "proof"));
            Require(entries["testhost"] != null && JsonNode.DeepEquals(Entries(direct), entries), label);
            var observed = Observe(proofs.Concat(direct), expected, true);
            if (wrong == null)
            {
                command.Environment["TEST_UNDECLARED_OUTPUTS_DIR"] = Combine(evidence, "wrong-proof");
                command.Environment["QUALIFICATION_CORELIB_SHA256"] = new string('0', 64);
                var log = Combine(evidence, "wrong-corelib.log");
                wrong = Run(command, log, 60, false);
                Require(wrong != 0 && File.ReadAllText(log).Contains("Qualification loaded wrong binary"), log);
            }
            var row = Node(new
            {
                assembly = selection["assembly"], framework = (string?)selection["framework"] ?? "net10.0", cases = cases.Length,
                outcomes = cases.CountBy(c => c.Outcome == "passed" ? "Passed" : "NotExecuted").ToDictionary(),
                exactNamesAndOutcomesMatch = Signature(cases, false) == Signature(control, false), reviewedNamesAndOutcomesMatch = true,
                processEntries = entries, rawTestSeconds = seconds
            }).AsObject();
            Console.WriteLine(row);
            row["observedSourceHashes"] = Node(observed);
            rows.Add(row);
            Write(Combine(results, "summary.json"), new { platform = "linux-arm64", tests = rows, compiledProducts = graph.Count,
                wrongCorelibExit = wrong, scope = "selected suites on graph-built source framework with shared native producers" });
        }
    }

    static JsonNode Compare(JsonObject raw, JsonObject graph)
    {
        var kind = (string)raw["case"]!;
        Require((string?)graph["case"] == (kind == "unchanged" ? "whole-recovery" : kind), "Cases differ");
        foreach (var key in new[] { "contractSha256", "editToken", "sourceEdits", "signatures", "outcomes" })
            Require(raw.ContainsKey(key) && graph.ContainsKey(key) && JsonNode.DeepEquals(raw[key], graph[key]), key);
        var files = raw["files"]!.AsObject();
        var compiled = graph["files"]!.AsObject().Where(p => GetExtension(p.Key) is ".dll" or ".pdb" or ".resources" &&
            !(p.Key.StartsWith("artifacts/obj/") && p.Key.Contains("/PreTrim/"))).ToDictionary();
        Require(files.Count == compiled.Count, "Compiled file counts differ");
        foreach (var (path, record) in files)
        {
            Require(compiled.TryGetValue(path, out var other) && (string)record!["sha256"]! == (string)other!["sha256"]!, path);
            Require((int)record!["mode"]! is 420 or 484 && (int)other!["mode"]! == 365, "Unexpected managed mode: " + path);
        }
        Require((int)raw["executedTests"]! == 9 && (int)graph["executedTests"]! + (int)graph["remoteTestHits"]! == 9 &&
            (int)graph["localTestHits"]! == 0, "Unequal test work or local cache hit");
        return Node(new
        {
            @case = kind, rawSeconds = raw["commandSeconds"], graphSeconds = graph["buildAndTestSeconds"] ?? graph["commandSeconds"],
            graphInterphaseCheckSeconds = graph["interphaseCheckSeconds"], rawRestoreSeconds = raw["restoreSeconds"],
            rawBuildSeconds = raw["buildSeconds"], rawPublicationSeconds = raw["publicationSeconds"], rawTestSeconds = raw["testSeconds"],
            graphBuildSeconds = graph["buildSeconds"], graphTestSeconds = graph["testCommandSeconds"],
            graphExecutedTests = graph["executedTests"], graphRemoteTestHits = graph["remoteTestHits"], rawExecutedTests = raw["executedTests"],
            compiledFiles = compiled.Count, managedModePolicy = "raw SDK 0644/0744; Bazel action outputs 0555; graph producer/consumer modes verified separately",
            outcomes = raw["outcomes"], scope = raw["scope"]
        });
    }
}
