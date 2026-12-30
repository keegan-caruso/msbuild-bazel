using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

internal sealed partial class Qualification
{
    private sealed record ActionRow(string mnemonic, bool cacheHit, string? targetLabel, string[]? commandArgs,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? sdkDigests,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonNode? metrics)
    {
        public bool IsTest() => mnemonic == "TestRunner" && commandArgs is [var first, ..]
            && first.EndsWith("/test-setup.sh", StringComparison.Ordinal);
    }

    private sealed record Input(string path, long logicalBytes, string? sha256);

    // Bazel writes a sequence of top-level JSON objects. Drop large input arrays after each action.
    private static List<ActionRow> Actions(string log, Dictionary<string, Input>? files = null)
    {
        List<ActionRow> rows = [];
        var reader = new Utf8JsonReader(File.ReadAllBytes(log), new JsonReaderOptions { AllowMultipleValues = true });
        while (reader.Read())
        {
            var row = JsonNode.Parse(ref reader)!;
            string name = row["mnemonic"]?.ToString() ?? "";
            string[]? digests = name != "SourceSdkArchive" ? null : (row["actualOutputs"]?.AsArray() ?? [])
                .Where(x => x!["path"]!.ToString().EndsWith("/archive.generated/sdk.tar.gz", StringComparison.Ordinal))
                .Select(x => x!["digest"]!["hash"]!.ToString()).ToArray();
            var action = new ActionRow(name, row["cacheHit"]?.GetValue<bool>() ?? false, row["targetLabel"]?.ToString(),
                row["commandArgs"]?.Deserialize<string[]>(), digests, null);
            if (files != null && action.IsTest())
            {
                action = action with { metrics = row["metrics"]?.DeepClone() ?? new JsonObject() };
                foreach (var input in row["inputs"]?.AsArray() ?? [])
                {
                    var match = Regex.Match(input!["path"]?.ToString() ?? "", @"(?:^|/)smoke\.runfiles/(.+)$");
                    if (!match.Success) continue;
                    var path = match.Groups[1].Value;
                    var digest = input["digest"];
                    files[path] = new(path, long.Parse(digest?["sizeBytes"]?.ToString() ?? "0", CultureInfo.InvariantCulture),
                        digest?["hash"]?.ToString());
                }
            }
            rows.Add(action);
        }
        return rows;
    }

    private static void CheckDirect(string path, bool requireHit, bool split = false)
    {
        string[] expected = split
            ? ["SourceSdkAssemble", "SourceSdkComponentCompiler", "SourceSdkComponentFsharp", "SourceSdkComponentRuntime"]
            : ["SourceSdkBuild"];
        var producers = Actions(path).Where(x => x.mnemonic is "SourceSdkBuild" or "SourceSdkAssemble" or "SourceSdkArchive" or "SourceSdkLayout"
            || x.mnemonic.StartsWith("SourceSdkComponent", StringComparison.Ordinal)).ToArray();
        Require(producers.Select(x => x.mnemonic).Order(StringComparer.Ordinal).SequenceEqual(expected)
            && (!requireHit || producers.All(x => x.cacheHit)), "Expected direct SDK actions " + string.Join(", ", expected) + " in " + path);
    }

    private static void CheckGraph(string path) =>
        Require(Actions(path).Where(x => x.mnemonic == "MSBuildGraph").ToArray() is [{ cacheHit: true }], "Expected a cached graph in " + path);

    private static double? ExecutionSeconds(List<ActionRow> rows)
    {
        double? seconds = null;
        foreach (var action in rows.Where(x => x.IsTest() && !x.cacheHit))
        {
            var duration = action.metrics?["executionWallTime"]?.ToString();
            if (duration == null) return null;
            seconds = (seconds ?? 0) + double.Parse(duration.TrimEnd('s'), CultureInfo.InvariantCulture);
        }
        return seconds;
    }

    private static object Inventory(string path, Dictionary<string, Input> inputs, string? expectedRuntime)
    {
        var files = inputs.Values.OrderBy(x => x.path, StringComparer.Ordinal).ToArray();
        Write(path, new { files });
        var frameworkLayouts = files.GroupBy(x => Regex.Match(x.path, @"^(.*?/shared/[^/]+/[^/]+)(?:/|$)").Groups[1].Value)
            .Where(g => g.Key != "").ToDictionary(g => g.Key, g => new { fileCount = g.Count(), logicalBytes = g.Sum(f => f.logicalBytes) });
        if (expectedRuntime != null)
        {
            Require(frameworkLayouts.Keys.Select(x => x.Split("/shared/")[0]).Distinct().Count() == 1 &&
                frameworkLayouts.Keys.Any(x => x.EndsWith("/shared/Microsoft.NETCore.App/" + expectedRuntime, StringComparison.Ordinal)),
                "Smoke profile requires one runtime layout in " + path);
        }
        return new { path, source = "execution-log", available = files.Length > 0,
            fileCount = files.Length, logicalBytes = files.Sum(x => x.logicalBytes), frameworkLayouts };
    }

    private static object Profile(string path)
    {
        var data = Read(path);
        var events = (data is JsonArray ? data : data["traceEvents"])!.AsArray().OfType<JsonObject>().Where(e => (string?)e["ph"] == "X");
        var staging = events.Where(e => (string?)e["cat"] == "remote output download" && (string?)e["name"] == "stage remote inputs").ToList();
        var tests = events.Where(e => (string?)e["args"]?["mnemonic"] == "TestRunner" && (string?)e["args"]?["target"] == "//:smoke").ToList();
        static double Start(JsonObject e) => (double)e["ts"]!;
        static double End(JsonObject e) => Start(e) + (double)e["dur"]!;
        static double? Seconds(List<JsonObject> spans) => spans.Count == 0 ? null : spans.Sum(e => (double)e["dur"]!) / 1_000_000;
        var scoped = staging.Where(e => tests.Any(t => JsonNode.DeepEquals(e["tid"], t["tid"]) && Start(t) <= Start(e) && End(e) <= End(t))).ToList();
        return new
        {
            path, remoteInputStagingSpanCount = staging.Count, remoteInputStagingSpanSeconds = Seconds(staging),
            testRemoteInputStagingSpanCount = scoped.Count, testRemoteInputStagingSpanSeconds = Seconds(scoped),
            note = "Summed spans may overlap. Test attribution requires matching lane and containment. Null means unavailable. Not wire traffic."
        };
    }
}
