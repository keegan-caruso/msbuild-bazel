internal sealed partial class Qualification
{
    private static void CheckWatch(string root, string workspace, string graph, string source,
        Dictionary<string, string> env, string[] watch, string name, bool hot, JsonObject result,
        SortedDictionary<string, string> baseline)
    {
        string log = Combine(root, name + ".log");
        var start = new ProcessStartInfo(Python) { WorkingDirectory = workspace, RedirectStandardInput = true };
        foreach (var (key, value) in env) start.Environment[key] = value;
        start.ArgumentList.Add(Combine(Here, "watch_terminal.py"));
        start.ArgumentList.Add(log);
        foreach (string argument in watch) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        int Calls() => File.ReadLines(Combine(root, "handoffs.jsonl")).Count();
        IEnumerable<JsonNode> Records(string prefix) =>
            File.ReadAllText(log).Split('\n').SkipLast(1).Where(l => l.StartsWith(prefix, StringComparison.Ordinal))
                .Select(l => JsonNode.Parse(l[prefix.Length..])!);
        JsonNode Wait(Func<JsonNode, bool> match, bool first = true)
        {
            var timer = Stopwatch.StartNew();
            while (!process.HasExited && timer.Elapsed.TotalSeconds < 180)
            {
                if (File.Exists(log))
                {
                    if (File.ReadAllText(log).Contains("Fix the error to continue"))
                        throw new InvalidOperationException("Watch build failed, see " + log);
                    var rows = Records("WATCH_PROBE=").Where(match);
                    if ((first ? rows.FirstOrDefault() : rows.LastOrDefault()) is JsonNode row) return row;
                }
                Thread.Sleep(200);
            }
            throw new InvalidOperationException("Watch event missing in " + log);
        }
        try
        {
            var initial = Wait(_ => !hot || File.ReadAllText(log).Contains("Waiting for changes"), first: false);
            Require((bool)initial["hot"]! == hot, initial.ToString());
            if (hot)
            {
                Require((string)initial["root"]! == env["DOTNET_ROOT"] && (string)initial["arch"]! == "Arm64", initial.ToString());
                Require(Artifacts(workspace).SequenceEqual(baseline) && Artifacts(graph).SequenceEqual(baseline), "Unexpected watch baseline");
                var pdbs = Records("PDB=").ToArray();
                Require(pdbs.Length == 2 && pdbs.All(p => p["documents"]!.AsArray().All(d =>
                    ((string)d!).StartsWith(workspace + "/", StringComparison.Ordinal))), "Incorrect PDB documents");
                result["pdbs"] = new JsonArray(pdbs);
            }
            else
            {
                Require((string)initial["value"]! == "after", initial.ToString());
                Thread.Sleep(2000);
            }
            var before = Artifacts(graph);
            int calls = Calls();
            string expected = hot ? "after" : "restart";
            EditFile(source, hot ? "\"before\"" : "\"after\"", Literal(expected), all: true);
            if (hot)
            {
                var changed = Wait(row => (string)row["value"]! == expected);
                Require((int)changed["pid"]! == (int)initial["pid"]! && (string)changed["id"]! == (string)initial["id"]! &&
                    (int)changed["count"]! > (int)initial["count"]!, "Hot reload lost process state");
                Require(Artifacts(workspace).SequenceEqual(baseline) && Artifacts(graph).SequenceEqual(baseline) && Calls() == calls,
                    "Hot reload changed disk artifacts or rebuilt the graph");
                result["hotReload"] = changed;
                process.StandardInput.Write('\x12');
                process.StandardInput.Flush();
            }
            var restarted = Wait(row => (string)row["id"]! != (string)initial["id"]!);
            Require((int)restarted["pid"]! != (int)initial["pid"]! && (int)restarted["count"]! == 0 &&
                (string)restarted["value"]! == expected, restarted.ToString());
            var rebuilt = Artifacts(graph);
            Require(!rebuilt.SequenceEqual(before) && rebuilt.SequenceEqual(Artifacts(workspace)) && Calls() > calls, "Expected a full graph rebuild");
            if (hot)
            {
                result["initial"] = initial;
                result["forcedRestart"] = restarted;
                result["baseline"] = JsonSerializer.SerializeToNode(baseline);
                result["rebuilt"] = JsonSerializer.SerializeToNode(rebuilt);
                result["sameProcessState"] = true;
                result["hotReloadDiskUnchanged"] = true;
                result["graphRebuildOnRestart"] = true;
            }
            else result["sourceEditRestart"] = JsonSerializer.SerializeToNode(new { before = initial, after = restarted, graphRebuilt = true, diskChanged = true });
        }
        finally
        {
            process.StandardInput.Close();
            if (!process.WaitForExit(35000)) process.Kill(entireProcessTree: true);
        }
    }
}
