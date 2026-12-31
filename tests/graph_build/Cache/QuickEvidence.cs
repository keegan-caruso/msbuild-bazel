using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

internal sealed partial class Qualification
{
    static IEnumerable<JsonObject> Spawns(string log) => RecoveryTools.ExecutionLog(log, [],
        ["mnemonic", "runner", "cacheHit", "commandArgs", "inputs", "listedOutputs", "environmentVariables"]);

    static bool Hit(JsonObject row) => (bool?)row["cacheHit"] == true;
    static string? Kind(JsonObject row) => (string?)row["mnemonic"];

    static JsonObject[] CheckActions(JsonObject report, List<JsonObject> entries, bool recovered)
    {
        var graphs = entries.Where(row => Kind(row) == "MSBuildGraph").ToArray();
        var tests = entries.Where(row => Kind(row) == "TestRunner" && row["commandArgs"] is JsonArray { Count: > 0 } args &&
            ((string)args[0]!).EndsWith("/test-setup.sh", StringComparison.Ordinal)).ToArray();
        Require(graphs.Length > 0 && graphs.All(r => Hit(r) == recovered), "Unexpected graph action recovery");
        Require(tests.Length > 0 && !tests.Any(Hit), "Forced test did not execute");
        report["graphActions"] = graphs.Length;
        report["graphHits"] = graphs.Count(Hit);
        report["executedTests"] = tests.Length;
        return graphs;
    }

    static JsonObject CheckLocal(JsonObject report, List<JsonObject> entries, string root, string step)
    {
        var sync = entries.Where(r => Kind(r) == "MSBuildSyncPrepare").ToArray();
        Require(sync.Length == 1 && Hit(sync[0]) == (step != "seed"), step + " unexpected contract cache status");
        var phase = new JsonObject { ["contractHit"] = Hit(sync[0]) };
        var graphs = CheckActions(phase, entries, step == "consumer");
        Require(graphs.Length == 1 && (int?)Read(Combine(root, "report.json"))["evaluatedProjects"] == 3,
            "Expected one three-project graph");
        var bootstrap = entries.Where(r => Kind(r) == "MSBuildGraphBootstrap").ToArray();
        Require(bootstrap.Length == 1 && Hit(bootstrap[0]) == (step == "consumer"), step + " unexpected runner cache status");
        phase["runnerHit"] = Hit(bootstrap[0]);
        var runner = graphs[0]["inputs"]!.AsArray().Single(input =>
            ((string)input!["path"]!).EndsWith(".runner/GraphBuild.dll", StringComparison.Ordinal));
        var hash = (string?)runner!["digest"]?["hash"] ?? "";
        Require(Regex.IsMatch(hash, @"^[0-9a-f]{64}\z") &&
            (step == "seed" || hash == (string?)report["phases"]!["seed"]!["runnerSha256"]),
            step + " missing or changed GraphBuild.dll digest");
        phase["runnerSha256"] = hash;
        var outputs = graphs.SelectMany(r => r["listedOutputs"]!.AsArray()).Select(p => GetFileName((string)p!)).ToHashSet();
        Require(outputs.SetEquals(["workspace", "report.json"]) && Directory.Exists(Combine(root, "workspace")) &&
            File.Exists(Combine(root, "report.json")), "Unexpected or missing quickstart graph outputs");
        // Parameter files beside the declared outputs are local to each invocation.
        var snapshot = Products.Tree(root, outputs: outputs);
        phase["treeEntries"] = snapshot.Count;
        report["phases"]![step] = phase;
        return snapshot;
    }

    static void CheckCross(JsonObject report, List<JsonObject> entries, string root, string? seedFile)
    {
        bool recovered = (string?)report["phase"] == "action";
        var graph = CheckActions(report, entries, recovered).Single();
        report["spawns"] = JsonSerializer.SerializeToNode(entries.Select(r => new
            { mnemonic = Kind(r), cacheHit = Hit(r), runner = (string?)r["runner"] }));
        Require(!recovered || entries.All(r => Kind(r) == "TestRunner" || Hit(r)), "A build spawn missed the whole-action cache");
        report["graphReport"] = Read(Combine(root, "report.json"));
        report["tree"] = Products.Tree(Combine(root, "workspace"));
        var digest = Workload(report, graph);
        report["workloadSha256"] = digest;
        if (!recovered) return;

        var seed = Read(seedFile!).AsObject();
        foreach (var field in Identity)
            Require(JsonNode.DeepEquals(report[field], seed[field]), "Seed identity mismatch: " + field);
        var expected = SeedDigest(seed, seedFile!);
        report["seedWorkloadSha256"] = expected;
        report["seedFixtureSha256"] = (string)seed["fixtureSha256"]!;
        Require(expected == digest, "Declared graph workload differs from frozen seed");
        report["outputEntriesCompared"] = Compare(seed["tree"]!.AsObject(), report["tree"]!.AsObject());
        report["parityOmissions"] = new JsonArray();
        report["outputTreesMatch"] = true;
    }

    static int Compare(JsonObject expected, JsonObject actual)
    {
        Require(JsonNode.DeepEquals(expected, actual), "Graph product bytes/modes differ");
        return actual.Count;
    }

    static readonly string[] Identity = ["revision", "nonce", "inputTree", "toolchainPins"];

    static string SeedDigest(JsonObject seed, string path)
    {
        if (seed.ContainsKey("workloadSha256"))
        {
            var digest = (string?)seed["workloadSha256"] ?? "";
            Require(Regex.IsMatch(digest, @"^[0-9a-f]{64}\z"), "Invalid recorded seed workload digest");
            return digest;
        }
        // Only legacy seed reports need a companion execution log.
        var log = ChangeExtension(path, ".execution.json");
        if (!File.Exists(log)) log = Combine(GetDirectoryName(GetFullPath(path))!, "execution.json");
        return Workload(seed, Spawns(log).First(r => Kind(r) == "MSBuildGraph"));
    }

    static string Workload(JsonObject report, JsonObject graph)
    {
        var record = new JsonObject();
        foreach (var field in Identity) record[field] = report[field]!.DeepClone();
        foreach (var field in new[] { "commandArgs", "inputs", "listedOutputs", "environmentVariables" })
            record[field == "environmentVariables" ? "environment" : field] = graph[field]!.DeepClone();

        // Match the original compact, sorted-key, ASCII-only seed JSON exactly.
        var text = new StringBuilder();
        void Quote(string value)
        {
            text.Append('"');
            foreach (char c in value)
                if (c is >= ' ' and <= '~' && c is not ('"' or '\\')) text.Append(c);
                else text.Append(c switch
                {
                    '"' => "\\\"", '\\' => "\\\\", '\r' => "\\r", '\n' => "\\n", '\t' => "\\t",
                    '\b' => "\\b", '\f' => "\\f", _ => $"\\u{(int)c:x4}",
                });
            text.Append('"');
        }
        void Add(JsonNode? item)
        {
            if (item is JsonObject obj)
            {
                text.Append('{');
                foreach (var (key, value) in obj.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    Quote(key);
                    text.Append(':');
                    Add(value);
                    text.Append(',');
                }
                if (obj.Count > 0) text.Length--;
                text.Append('}');
            }
            else if (item is JsonArray array)
            {
                text.Append('[');
                foreach (var value in array) { Add(value); text.Append(','); }
                if (array.Count > 0) text.Length--;
                text.Append(']');
            }
            else if (item?.GetValueKind() == JsonValueKind.String) Quote((string)item!);
            else text.Append(item?.ToJsonString() ?? "null");
        }
        Add(record);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}
