using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;

internal sealed partial class Qualification
{
    private sealed record NativePhaseSummary(
        long wall_ms, long? bazel_cpu_ms, string[] execution_policy, Dictionary<string, long> spawn_totals,
        Dictionary<string, Dictionary<string, long>> spawns_by_mnemonic, long? unique_file_bytes,
        JsonNode? critical_path, Dictionary<string, long> host_network_bytes,
        Dictionary<string, int> executed, Dictionary<string, int> cache_hits,
        Dictionary<string, int> runners, Dictionary<string, int> executor_ids,
        Dictionary<string, string> products, string[] tests_cached, string[] tests_rerun);

    private sealed record NativeComparison(int configured_remote_workers, Dictionary<string, NativePhaseSummary> phases,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeWorkerEdit? worker_edit = null);

    private sealed record NativeWorkerEdit(string placement, string compression, long received_bytes, long sent_bytes,
        long worker_cpu_usec, long server_cpu_usec, long combined_bytes);

    private static int NativeCount(Dictionary<string, int> counts, string key) => counts.GetValueOrDefault(key);
    private static void NativeIncrement(Dictionary<string, int> counts, string key) => counts[key] = NativeCount(counts, key) + 1;
    private static bool NativeEqual<T>(Dictionary<string, T> left, Dictionary<string, T> right) =>
        left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var value) && EqualityComparer<T>.Default.Equals(pair.Value, value));

    private static void NativeSpawnMetrics(JsonObject row, Dictionary<string, long> totals, Dictionary<string, long> unique)
    {
        void Add(string key, long amount) => totals[key] = totals.GetValueOrDefault(key) + amount;
        if (row["metrics"] is JsonObject metrics)
        {
            if (metrics["inputBytes"] is JsonNode bytes) Add("bazel_input_bytes", long.Parse(bytes.ToString(), CultureInfo.InvariantCulture));
            foreach (var (field, key) in new[] { ("queueTime", "queue_ms"), ("setupTime", "setup_ms"), ("executionWallTime", "execution_wall_ms") })
                if (metrics[field] is JsonNode duration)
                {
                    string value = duration.ToString();
                    if (value.EndsWith('s')) value = value[..^1];
                    Add(key, checked((long)Math.Round(double.Parse(value, CultureInfo.InvariantCulture) * 1000, MidpointRounding.ToEven)));
                }
        }
        foreach (var input in row["inputs"]?.AsArray() ?? [])
        {
            if (input!["digest"] is not JsonObject { Count: > 0 } digest)
            {
                if (string.IsNullOrEmpty((string?)input["symlinkTargetPath"])) Add("unknown_files", 1);
                continue;
            }
            long size = long.Parse(digest["sizeBytes"]!.ToString(), CultureInfo.InvariantCulture);
            string hash = digest["hash"]!.ToString();
            Require(Regex.IsMatch(hash, @"\A[a-f0-9]{64}\z", RegexOptions.CultureInvariant), "Invalid input SHA-256");
            Require(size >= 0 && (!unique.TryGetValue(hash, out var previous) || previous == size), "Inconsistent input digest size");
            unique.TryAdd(hash, size);
            Add("declared_file_bytes", size);
        }
    }

    private static NativePhaseSummary NativeSummarize(string directory, string phase)
    {
        Dictionary<string, bool> tests = [];
        JsonObject? metrics = null;
        bool success = false;
        string[] policy = [];
        foreach (var row in ExecutionLogs.Records(Combine(directory, phase + ".bep")))
        {
            if (row["structuredCommandLine"] is JsonObject command && (string?)command["commandLineLabel"] == "canonical")
                policy = command["sections"]!.AsArray().SelectMany(section => section!["optionList"]?["option"]?.AsArray() ?? [])
                    .Where(option => (string?)option!["optionName"] is "jobs" or "remote_download_outputs" or "remote_download_regex")
                    .Select(option => option!["combinedForm"]!.ToString()).ToArray();
            if (row.ContainsKey("finished")) success = (bool?)row["finished"]?["overallSuccess"] ?? false;
            if (row.ContainsKey("buildMetrics")) metrics = row["buildMetrics"]!.AsObject();
            if (row["testSummary"] is JsonObject result)
            {
                var label = row["id"]!["testSummary"]!["label"]!.ToString();
                Require(!tests.ContainsKey(label) && (string?)result["overallStatus"] == "PASSED" &&
                    (int)result["totalRunCount"]! == 1, $"{phase}: failed or repeated test {label}");
                tests[label] = ((int?)result["totalNumCached"] ?? 0) == (int)result["totalRunCount"]!;
            }
        }
        Require(success && metrics is { Count: > 0 }, $"{phase}: missing successful BEP and build metrics");
        var timing = metrics["timingMetrics"]!;
        var network = metrics["networkMetrics"]?["systemNetworkStats"];
        Dictionary<string, int> actions = [], cached = [], runners = [], executors = [];
        Dictionary<string, string> products = [];
        Dictionary<string, long> unique = [];
        Dictionary<string, Dictionary<string, long>> byKind = [];
        foreach (var row in ExecutionLogs.Records(Combine(directory, phase + ".json")))
        {
            Require(((int?)row["exitCode"] ?? 0) == 0, $"{phase}: failed spawn");
            bool hit = (bool?)row["cacheHit"] ?? false;
            string kind = row["mnemonic"]!.ToString();
            NativeIncrement(hit ? cached : actions, kind);
            NativeIncrement(runners, row["runner"]!.ToString());
            if (!hit)
            {
                if (!byKind.TryGetValue(kind, out var values)) byKind[kind] = values = [];
                NativeSpawnMetrics(row, values, unique);
            }
            var host = (string?)row["executorHostname"];
            if (host is not (null or "" or "unknown") && !hit) NativeIncrement(executors, host);
            if (kind is not ("RuntimeNativeLink" or "RuntimeNativeArchive")) continue;
            foreach (var output in row["actualOutputs"]!.AsArray())
            {
                string path = output!["path"]!.ToString();
                if (!path.Contains("/edit/", StringComparison.Ordinal)) continue;
                string name = path.Split('/')[^1], digest = output["digest"]!["hash"]!.ToString();
                Require(!products.ContainsKey(name) && Regex.IsMatch(digest, @"\A[a-f0-9]{64}\z", RegexOptions.CultureInvariant),
                    $"{phase}: duplicate product or invalid SHA-256 for {name}");
                products[name] = digest;
            }
        }
        Dictionary<string, long> bytes = [];
        foreach (string key in new[] { "bytesSent", "bytesRecv" })
            if (network?[key] is JsonNode value) bytes[key] = long.Parse(value.ToString(), CultureInfo.InvariantCulture);
        Dictionary<string, long> totals = [];
        foreach (var values in byKind.Values)
            foreach (var (key, value) in values) totals[key] = totals.GetValueOrDefault(key) + value;
        return new(long.Parse(timing["wallTimeInMs"]!.ToString(), CultureInfo.InvariantCulture),
            timing["cpuTimeInMs"] is JsonNode cpu ? long.Parse(cpu.ToString(), CultureInfo.InvariantCulture) : null,
            policy, totals, byKind, totals.GetValueOrDefault("unknown_files") != 0 ? null : unique.Values.Sum(), timing["criticalPathTime"],
            bytes, actions, cached, runners, executors, products,
            tests.Where(pair => pair.Value).Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray(),
            tests.Where(pair => !pair.Value).Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray());
    }

    private static Dictionary<string, NativePhaseSummary> NativeMeasure(string directory)
    {
        var phases = new[] { "clean", "noop", "edit" }.ToDictionary(name => name, name => NativeSummarize(directory, name));
        foreach (string name in new[] { "revert", "recover" })
            if (new[] { ".bep", ".json" }.Any(suffix => File.Exists(Combine(directory, name + suffix))))
                phases[name] = NativeSummarize(directory, name);
        var clean = phases["clean"];
        var edit = phases["edit"];
        Require(clean.cache_hits.Count == 0 && edit.cache_hits.Count == 0 && NativeCount(clean.executed, "RuntimeNativeCompile") != 0,
            "Expected uncached clean and edit builds");
        Require(phases["noop"].runners.Count == 0 && phases["noop"].tests_rerun.Length == 0, "No-op spawned actions");
        Require(NativeCount(edit.executed, "MSBuildGraph") == 0 && NativeCount(edit.executed, "RuntimeNativeCompile") != 0,
            "Expected an incremental native edit without managed compilation");
        string[] receipt = Read(Combine(directory, "edited.sha256.json")).Deserialize<string[]>()!;
        var products = edit.products;
        bool runtime = products.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(NativeProbe.Libraries);
        HashSet<string> tests;
        string[] expected;
        if (runtime)
        {
            var affected = RuntimeAffected.Select(name => "//native_probe:" + name).ToHashSet(StringComparer.Ordinal);
            tests = RuntimeTests.Select(name => "//native_probe:" + name).ToHashSet(StringComparer.Ordinal);
            Require(tests.SetEquals(clean.tests_rerun) && affected.SetEquals(edit.tests_rerun), "Unexpected runtime test results");
            bool remote = clean.runners.ContainsKey("remote");
            foreach (var phase in phases.Keys)
                RuntimeCheckSpawns(ExecutionLogs.Records(Combine(directory, phase + ".json")), phase, remote,
                    verbose: false, stripped: NativeCount(clean.executed, "SourceSdkStripRuntime") != 0);
            expected = NativeProbe.Libraries.Select(name => products[name]).ToArray();
        }
        else if (products.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(["libclrjit.so"]) ||
                 products.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(["libcoreclr.so"]))
        {
            tests = [];
            expected = products.Values.ToArray();
            var counts = clean.executed;
            Require(NativeCount(counts, "RuntimeNativeConfigure") == 1 && NativeCount(counts, "RuntimeNativeLink") == 2 &&
                NativeCount(counts, "RuntimeNativeCompile") >= 3, "Incomplete clean object build");
            foreach (string phase in new[] { "edit", "revert" })
                if (phases.TryGetValue(phase, out var row))
                    Require(row.cache_hits.Count == 0 && NativeEqual(row.executed,
                        new() { ["RuntimeNativeCompile"] = 1, ["RuntimeNativeLink"] = 1 }), $"{phase}: expected one compile and link");
        }
        else throw new InvalidDataException("Unknown or incomplete edited products");
        foreach (var (phase, row) in phases)
            Require(tests.SetEquals(row.tests_rerun.Concat(row.tests_cached)), $"{phase}: inconsistent test inventory");
        Require(phases.ContainsKey(runtime ? "recover" : "revert"), "Incomplete recovery or revert evidence");
        Require(expected.SequenceEqual(receipt) && products.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(clean.products.Keys),
            "Native products disagree with the edit receipt or clean inventory");
        Require(products.All(pair => pair.Value != clean.products[pair.Key]), "An edited product was unchanged");
        if (phases.TryGetValue("revert", out var reverted))
            Require(NativeEqual(reverted.products, clean.products), "Revert did not restore clean products");
        if (phases.TryGetValue("recover", out var recovered))
            Require(recovered.executed.Count == 0 && recovered.tests_rerun.Length == 0 &&
                recovered.runners.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(["remote cache hit"]) && NativeEqual(recovered.products, products),
                "Expected cache-only recovery of the edited products");
        return phases;
    }

    private static NativeWorkerEdit NativeWorkerSample(string directory)
    {
        var data = Read(Combine(directory, "worker-edit.json"));
        Require(data["placement"] is JsonValue placementValue && placementValue.TryGetValue<string>(out var placement) &&
            !string.IsNullOrWhiteSpace(placement) && (string?)data["compression"] is "none" or "zstd", "Expected worker placement and compression");
        long Delta(string key)
        {
            long start = 0, end = 0;
            Require(data["before"]![key] is JsonValue startValue && startValue.TryGetValue<long>(out start) &&
                data["after"]![key] is JsonValue endValue && endValue.TryGetValue<long>(out end) && 0 <= start && start < end,
                "Invalid edit counters for " + key);
            return end - start;
        }
        long received = Delta("50051-rx"), sent = Delta("50051-tx");
        return new(data["placement"]!.ToString(), data["compression"]!.ToString(), received, sent,
            Delta("worker_cpu_usec"), Delta("server_cpu_usec"), received + sent);
    }

    private static Dictionary<string, int> NativeEditActions(string directory)
    {
        Dictionary<string, int> actions = [];
        foreach (var row in ExecutionLogs.Records(Combine(directory, "edit.json")))
        {
            string first = row["commandArgs"]?.AsArray().FirstOrDefault()?.ToString() ?? "";
            if ((string?)row["mnemonic"] == "TestRunner" && first.EndsWith("/generate-xml.sh", StringComparison.Ordinal)) continue;
            string digest = (string?)row["digest"]?["hash"] ?? "";
            Require(Regex.IsMatch(digest, @"\A[a-f0-9]{64}\z", RegexOptions.CultureInvariant), "Missing remote edit action digest");
            NativeIncrement(actions, digest);
        }
        return actions;
    }

    private static Dictionary<string, NativeComparison> NativeCompare(IEnumerable<(string Name, int Workers, string Directory)> cases, string? vary = null)
    {
        Dictionary<string, NativeComparison> results = [];
        Dictionary<string, NativePhaseSummary>? baseline = null;
        (int Workers, string Fixed, string[] Policy, Dictionary<string, int> Actions)? controls = null;
        HashSet<string> variants = [];
        foreach (var (name, workers, directory) in cases)
        {
            Require(name.Length != 0 && !results.ContainsKey(name), "Missing or duplicate case name: " + name);
            var phases = NativeMeasure(directory);
            var runners = phases.Where(pair => pair.Key != "recover").SelectMany(pair => pair.Value.runners.Keys).ToHashSet(StringComparer.Ordinal);
            string[] allowed = workers != 0 ? ["remote"] : ["linux-sandbox", "processwrapper-sandbox"];
            Require(workers >= 0 && runners.Count == 1 && runners.IsSubsetOf(allowed), name + ": worker count inconsistent with execution runners");
            NativeWorkerEdit? sample = null;
            bool sameControls = true;
            if (vary != null)
            {
                var edit = phases["edit"];
                Require(workers != 0 && edit.unique_file_bytes is not (null or 0) && edit.tests_rerun.Length != 0 &&
                    new[] { "--jobs", "--remote_download_outputs" }.All(edit.execution_policy.Select(flag => flag.Split('=')[0]).ToHashSet(StringComparer.Ordinal).Contains),
                    "Expected complete remote edit evidence");
                Require(edit.executor_ids.Count == edit.executed.Values.Sum(), "Expected a distinct executor for each edit spawn");
                sample = NativeWorkerSample(directory);
                variants.Add(vary == "placement" ? sample.placement : sample.compression);
                string fixedValue = vary == "compression" ? sample.placement : sample.compression;
                var actionDigests = NativeEditActions(directory);
                if (controls is { } previous)
                    sameControls = workers == previous.Workers && fixedValue == previous.Fixed &&
                        edit.execution_policy.SequenceEqual(previous.Policy) && NativeEqual(actionDigests, previous.Actions);
                controls = (workers, fixedValue, edit.execution_policy, actionDigests);
            }
            if (baseline != null)
                Require(sameControls && new[] { "clean", "edit" }.All(phase => NativeEqual(phases[phase].products, baseline[phase].products) &&
                    NativeEqual(phases[phase].executed, baseline[phase].executed)), name + ": different products, actions or controls across cases");
            results[name] = new(workers, phases, sample);
            baseline = phases;
        }
        Require(vary == null || variants.Count >= 2, "Expected at least two values for " + vary);
        return results;
    }

    private static JsonNode? NativeSortedJson(JsonNode? value) => value switch
    {
        JsonObject mapping => new JsonObject(mapping.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => KeyValuePair.Create(pair.Key, NativeSortedJson(pair.Value)))),
        JsonArray items => new JsonArray(items.Select(NativeSortedJson).ToArray()),
        _ => value?.DeepClone(),
    };

    internal static void NativeMetrics(string[] args)
    {
        List<string> remaining = [.. args];
        string? vary = Option(remaining, "--vary");
        if (vary != null && vary is not ("placement" or "compression")) throw new ArgumentException("Expected --vary placement|compression");
        args = [.. remaining];
        List<(string Name, int Workers, string Directory)> cases = [];
        for (int index = 0; index < args.Length; index += 4)
        {
            if (args[index] != "--case" || index + 3 >= args.Length)
                throw new ArgumentException("Expected --case LABEL REMOTE_WORKERS EVIDENCE (repeat for comparisons)");
            cases.Add((args[index + 1], int.Parse(args[index + 2], CultureInfo.InvariantCulture), args[index + 3]));
        }
        if (cases.Count == 0) throw new ArgumentException("Expected at least one --case LABEL REMOTE_WORKERS EVIDENCE");
        Console.WriteLine(NativeSortedJson(JsonSerializer.SerializeToNode(NativeCompare(cases, vary)))!.ToJsonString(Format));
    }
}
