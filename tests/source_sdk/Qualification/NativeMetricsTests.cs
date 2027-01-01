internal sealed partial class Qualification
{
    private static void NativeWriteRows(string path, IEnumerable<JsonObject> rows) =>
        File.WriteAllText(path, string.Join('\n', rows.Select(row => row.ToJsonString())));

    private static void NativePhase(string directory, string name, string? digest, bool hit = false)
    {
        List<JsonObject> rows = [];
        if (name != "noop")
        {
            string runner = hit ? "remote cache hit" : "remote";
            rows = RuntimeTrace(name, runner);
            if (name != "edit") rows.AddRange(RuntimeTrace("edit", runner).Skip(2).Take(4));
            foreach (var row in rows)
            {
                row["cacheHit"] = hit;
                row["executorHostname"] = "node-a";
                if ((string?)row["mnemonic"] is not ("RuntimeNativeLink" or "RuntimeNativeArchive")) continue;
                bool shared = (string?)row["mnemonic"] == "RuntimeNativeLink";
                string path = "a/edit/libSystem.Native." + (shared ? "so" : "a");
                string value = shared ? digest! : new string(digest == new string('b', 64) ? 'd' : 'e', 64);
                row["actualOutputs"] = new JsonArray(new JsonObject { ["path"] = path, ["digest"] = new JsonObject { ["hash"] = value } });
            }
            rows.Add(new JsonObject { ["mnemonic"] = "TestRunner", ["runner"] = runner, ["cacheHit"] = hit, ["inputs"] = new JsonArray(),
                ["commandArgs"] = new JsonArray("tool/generate-xml.sh"), ["targetLabel"] = "//native_probe:core" });
        }
        List<JsonObject> events = [];
        foreach (string label in new[] { "core", "web", "native_test", "stable", "control" })
        {
            bool cached = name is "noop" or "recover" || name == "edit" && label is "stable" or "control";
            events.Add(new JsonObject { ["id"] = new JsonObject { ["testSummary"] = new JsonObject { ["label"] = "//native_probe:" + label } },
                ["testSummary"] = new JsonObject { ["overallStatus"] = "PASSED", ["totalRunCount"] = 1, ["totalNumCached"] = cached ? 1 : 0 } });
        }
        events.Add(new JsonObject { ["finished"] = new JsonObject { ["overallSuccess"] = true } });
        events.Add(new JsonObject { ["buildMetrics"] = new JsonObject {
            ["timingMetrics"] = new JsonObject { ["wallTimeInMs"] = "223", ["criticalPathTime"] = "0.1s" },
            ["networkMetrics"] = new JsonObject { ["systemNetworkStats"] = new JsonObject { ["bytesSent"] = "27" } } } });
        NativeWriteRows(Combine(directory, name + ".json"), rows);
        NativeWriteRows(Combine(directory, name + ".bep"), events);
    }

    private static string NativeSeed(string directory, string? digest = null)
    {
        Directory.CreateDirectory(directory);
        digest ??= new string('a', 64);
        Write(Combine(directory, "edited.sha256.json"), new[] { digest, new string('e', 64) });
        NativePhase(directory, "clean", new string('b', 64));
        NativePhase(directory, "noop", null);
        NativePhase(directory, "edit", digest);
        NativePhase(directory, "recover", digest, hit: true);
        return directory;
    }

    private static string NativeTrial(string directory, string placement, string compression, int jobs = 2, string action = "b", long received = 800)
    {
        NativeSeed(directory);
        Write(Combine(directory, "worker-edit.json"), new
        {
            placement, compression,
            before = new Dictionary<string, long> { ["50051-rx"] = 100, ["50051-tx"] = 11, ["worker_cpu_usec"] = 60, ["server_cpu_usec"] = 80 },
            after = new Dictionary<string, long> { ["50051-rx"] = received, ["50051-tx"] = 31, ["worker_cpu_usec"] = 70, ["server_cpu_usec"] = 100 },
        });
        string log = Combine(directory, "edit.json");
        var rows = ExecutionLogs.Records(log).ToArray();
        for (int index = 0; index < rows.Length; index++)
        {
            var row = rows[index];
            row["executorHostname"] = "worker-" + index;
            row["digest"] = new JsonObject { ["hash"] = string.Concat(Enumerable.Repeat(action, 64)) };
            row["commandArgs"] ??= new JsonArray("test-setup.sh");
            foreach (var input in row["inputs"]!.AsArray())
                input!["digest"] = new JsonObject { ["hash"] = new string('d', 64), ["sizeBytes"] = "14" };
        }
        NativeWriteRows(log, rows);
        JsonObject command = new() { ["commandLineLabel"] = "canonical", ["sections"] = new JsonArray(new JsonObject
        {
            ["optionList"] = new JsonObject { ["option"] = new JsonArray(
                new JsonObject { ["optionName"] = "jobs", ["combinedForm"] = "--jobs=" + jobs },
                new JsonObject { ["optionName"] = "remote_download_outputs", ["combinedForm"] = "--remote_download_outputs=toplevel" }) },
        }) };
        File.AppendAllText(Combine(directory, "edit.bep"), "\n" + new JsonObject { ["structuredCommandLine"] = command }.ToJsonString());
        return directory;
    }

    private static void NativeAdditionalMetricsTests(string root)
    {
        string directory = NativeSeed(Combine(root, "native-metrics-files"));
        string log = Combine(directory, "edit.json");
        var rows = ExecutionLogs.Records(log).ToArray();
        foreach (var row in rows)
            foreach (var input in row["inputs"]!.AsArray())
                input!["digest"] = new JsonObject { ["hash"] = new string('f', 64), ["sizeBytes"] = "23" };
        foreach (var row in rows.Take(2))
            row["metrics"] = new JsonObject { ["inputBytes"] = "54", ["queueTime"] = "1.001s", ["setupTime"] = "0.020s", ["executionWallTime"] = "0.300s" };
        NativeWriteRows(log, rows);
        var result = NativeSummarize(directory, "edit");
        Require(result.unique_file_bytes == 23 && NativeEqual(result.spawn_totals, new Dictionary<string, long>
        {
            ["declared_file_bytes"] = 23 * rows.Sum(row => row["inputs"]!.AsArray().Count), ["bazel_input_bytes"] = 108,
            ["queue_ms"] = 2002, ["setup_ms"] = 40, ["execution_wall_ms"] = 600,
        }), "File and spawn metrics units");
        Require(result.spawns_by_mnemonic["TestRunner"]["declared_file_bytes"] == 92 && NativeSummarize(directory, "recover").spawn_totals.Count == 0,
            "Test input accounting and cached spawn metrics");
        rows[0]["inputs"]![0]!["digest"]!["sizeBytes"] = "21";
        NativeWriteRows(log, rows);
        Reject(() => NativeSummarize(directory, "edit"), "digest size");

        directory = Combine(root, "native-metrics-trials");
        string other = Combine(directory, "other");
        (string, int, string)[] cases = [("base", 1, directory), ("variant", 1, other)];
        NativeTrial(directory, "near", "none");
        NativeTrial(other, "far", "none");
        var sample = NativeCompare(cases, "placement")["variant"].worker_edit;
        Require(sample == new NativeWorkerEdit("far", "none", 700, 20, 10, 20, 720), "Independent worker counters");
        NativeTrial(other, "near", "zstd");
        Require(NativeCompare(cases, "compression")["variant"].worker_edit!.compression == "zstd", "Compression comparison");
        Reject(() => NativeCompare([cases[0], ("variant", 2, other)], "compression"), "controls");
        log = Combine(other, "edit.json");
        File.WriteAllText(log, File.ReadAllText(log).Replace("\"worker-1\"", "\"worker-0\"", StringComparison.Ordinal));
        Reject(() => NativeCompare(cases, "compression"), "distinct executor");
        foreach (var change in new (string Placement, string Compression, int Jobs, string Action, long Received)[]
        {
            ("far", "zstd", 2, "b", 800), ("near", "zstd", 3, "b", 800), ("near", "zstd", 2, "c", 800),
            ("near", "zstd", 2, "b", 50), ("near", "none", 2, "b", 800),
        })
        {
            NativeTrial(other, change.Placement, change.Compression, change.Jobs, change.Action, change.Received);
            Reject(() => NativeCompare(cases, "compression"));
        }
        // Leave valid placement and compression fixtures for cross-language CLI replay.
        NativeTrial(other, "near", "zstd");
        NativeTrial(Combine(directory, "far"), "far", "none");
    }

    internal static void TestNativeMetrics(string root)
    {
        NativeAdditionalMetricsTests(root);
        string Case(string name) => NativeSeed(Combine(root, "native-metrics-" + name));
        string directory = Case("counts");
        var measured = NativeMeasure(directory);
        var edit = measured["edit"];
        Require(edit.tests_rerun.Length == 3 && NativeCount(edit.executed, "TestRunner") == 4, "Native test labels versus XML actions");
        Require(edit.host_network_bytes.Count == 1 && edit.host_network_bytes["bytesSent"] == 27 && edit.wall_ms == 223 &&
            edit.critical_path!.ToString() == "0.1s", "Native metrics units");
        Require(NativeEqual(edit.executor_ids, new() { ["node-a"] = 9 }) && measured["recover"].executor_ids.Count == 0 &&
            measured["recover"].tests_cached.Length == 5, "Native executor provenance");

        foreach (var (digest, hit) in new[] { (new string('a', 64), false), (new string('c', 64), true) })
        {
            string folder = Case("recovery-" + hit);
            NativePhase(folder, "recover", digest, hit);
            Reject(() => NativeMeasure(folder), hit ? "cache-only" : "unexpected");
        }
        directory = Case("failed-build");
        File.WriteAllText(Combine(directory, "edit.bep"), """{"finished":{"overallSuccess":false}}""");
        Reject(() => NativeMeasure(directory), "successful BEP");

        directory = Case("different-bytes");
        var other = NativeSeed(Combine(directory, "other"), new string('c', 64));
        Reject(() => NativeCompare([("one", 1, directory), ("two", 2, other)]), "different products");

        directory = Case("workers");
        Require(NativeCompare([("two", 2, directory)])["two"].configured_remote_workers == 2, "Configured remote workers");
        Reject(() => NativeCompare([("local", 0, directory)]), "worker count");

        directory = Case("incomplete");
        foreach (string suffix in new[] { "json", "bep" }) File.Delete(Combine(directory, "recover." + suffix));
        Reject(() => NativeMeasure(directory), "Incomplete");

        directory = Case("incomplete-test-logs");
        foreach (string phase in new[] { "recover", "edit" })
        {
            string path = Combine(directory, phase + ".json"), original = File.ReadAllText(path);
            File.WriteAllText(path, string.Join('\n', original.Split('\n').Where(line => !line.Contains("TestRunner", StringComparison.Ordinal))));
            Reject(() => NativeMeasure(directory), "test counts");
            File.WriteAllText(path, original);
        }

        directory = Case("swapped");
        string receipt = Combine(directory, "edited.sha256.json");
        Write(receipt, Read(receipt).Deserialize<string[]>()!.Reverse().ToArray());
        Reject(() => NativeMeasure(directory), "receipt");

        directory = Case("vm-revert");
        foreach (string suffix in new[] { "json", "bep" }) File.Delete(Combine(directory, "recover." + suffix));
        Write(Combine(directory, "edited.sha256.json"), new[] { new string('a', 64) });
        JsonObject compile = new() { ["mnemonic"] = "RuntimeNativeCompile", ["runner"] = "processwrapper-sandbox" };
        foreach (string phase in new[] { "clean", "noop", "edit", "revert" })
        {
            string digest = new(phase == "edit" ? 'a' : 'b', 64);
            NativePhase(directory, phase, digest);
            string bep = Combine(directory, phase + ".bep");
            NativeWriteRows(bep, ExecutionLogs.Records(bep).TakeLast(2).ToArray());
            JsonObject link = new() { ["mnemonic"] = "RuntimeNativeLink", ["runner"] = "processwrapper-sandbox",
                ["actualOutputs"] = new JsonArray(new JsonObject { ["path"] = "a/edit/libcoreclr.so", ["digest"] = new JsonObject { ["hash"] = digest } }) };
            List<JsonObject> rows = phase == "noop" ? [] : [compile, link];
            if (phase == "clean") rows.AddRange([compile, compile, RuntimeMerge(compile, new() { ["mnemonic"] = "RuntimeNativeConfigure" }),
                RuntimeMerge(link, new() { ["actualOutputs"] = new JsonArray() })]);
            NativeWriteRows(Combine(directory, phase + ".json"), rows);
        }
        Require(NativeEqual(NativeMeasure(directory)["revert"].products, new() { ["libcoreclr.so"] = new string('b', 64) }), "VM revert products");
        string revert = Combine(directory, "revert.json"), valid = File.ReadAllText(revert);
        foreach (var (invalid, error) in new[]
        {
            (valid.Replace(new string('b', 64), new string('a', 64), StringComparison.Ordinal), "restore"),
            (valid.Replace("processwrapper-sandbox", "local", StringComparison.Ordinal), "worker count"),
            (valid + "\n" + compile.ToJsonString(), "one compile"),
        })
        {
            File.WriteAllText(revert, invalid);
            Reject(() => NativeCompare([("local", 0, directory)]), error);
        }

        // DM03 strip actions are inferred from clean evidence and checked in every phase.
        directory = Case("stripped");
        foreach (var (phase, count) in new[] { ("clean", 6), ("edit", 1), ("recover", 6) })
        {
            string path = Combine(directory, phase + ".json");
            var rows = ExecutionLogs.Records(path).ToList();
            var strip = RuntimeMerge(rows[0], new() { ["mnemonic"] = "SourceSdkStripRuntime" });
            rows.AddRange(Enumerable.Repeat(strip, count));
            NativeWriteRows(path, rows);
        }
        Require(NativeCount(NativeMeasure(directory)["edit"].executed, "SourceSdkStripRuntime") == 1, "Selective stripped metrics");
    }
}
