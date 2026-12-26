using System.Text.Json.Nodes;

internal static class PartitionProfile
{
    static JsonObject Read(string file) => JsonNode.Parse(File.ReadAllText(file))!.AsObject();

    static double Median(IEnumerable<double> values)
    {
        var ordered = values.Order().ToArray();
        if (ordered.Length == 0)
            throw new InvalidDataException("Missing profile samples");
        return (ordered[(ordered.Length - 1) / 2] + ordered[ordered.Length / 2]) / 2;
    }

    internal static JsonObject Calibrate(string directory, string? editsFile = null)
    {
        var graph = Read(Path.Combine(directory, "graph.json"));
        var paths = graph["projects"]!.AsArray().Select(p => (string)p!["path"]!).ToHashSet();
        var groups = graph["benchmarkGroups"]!.AsObject();
        var edits = editsFile is null ? new JsonObject() : Read(editsFile);
        foreach (var (path, weights) in edits)
            if (!paths.Contains(path) || weights!.AsObject().Any(w => w.Key is not ("bodyEdits" or "apiEdits")))
                throw new InvalidDataException($"Invalid profile edits for {path}");

        var samples = Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal)
            .Where(file => Path.GetFileName(file) != "graph.json" && File.Exists(Path.ChangeExtension(file, ".profile.gz")))
            .SelectMany(file => Read(file)["actions"]!.AsArray())
            .ToLookup(action => (string)action!["target"]!, action => action!);
        if (samples.Any(group => !groups.ContainsKey(group.Key)))
            throw new InvalidDataException("Unknown profile target");

        var projects = new JsonObject();
        var overhead = new List<(int External, double Cost)>();
        foreach (var (target, members) in groups)
        {
            var records = samples[target].ToArray();
            var count = members!.AsArray().Count;
            if (count == 0 || records.Length == 0 || records.Any(a => (int)a["compilerTasks"]! != count))
                throw new InvalidDataException($"Incomplete compiler counts for {target}");
            var cost = Math.Max(1, Math.Round(Median(records.Select(a => (double)a["executionSeconds"]!)) * 1000 / count));
            foreach (var member in members.AsArray())
            {
                var path = (string)member!;
                var weights = edits[path]?.DeepClone().AsObject() ?? new JsonObject();
                weights["compileCost"] = checked((int)cost);
                projects.Add(path, weights);
            }
            overhead.Add(((int)records[0]["externalCount"]!,
                Median(records.Select(a => ((double)a["actionSeconds"]! - (double)a["executionSeconds"]!) * 1000))));
        }
        if (!paths.SetEquals(projects.Select(p => p.Key)))
            throw new InvalidDataException("Incomplete profile ownership");

        // Estimate staging cost only from groups with enough extra dependencies.
        var minimum = overhead.Min(row => row.External);
        var baseline = Median(overhead.Where(row => row.External == minimum).Select(row => row.Cost));
        var slopes = overhead.Where(row => row.External - minimum >= 8).Select(row => (row.Cost - baseline) / (row.External - minimum));
        var externalCost = Math.Max(0, Math.Round(Median(slopes)));
        var setupCost = Math.Max(1, Math.Round(baseline - minimum * externalCost));
        return new JsonObject
        {
            ["version"] = 1, ["graphId"] = graph["graphId"]!.DeepClone(),
            ["setupCost"] = checked((int)setupCost), ["externalCost"] = checked((int)externalCost), ["projects"] = projects
        };
    }
}
