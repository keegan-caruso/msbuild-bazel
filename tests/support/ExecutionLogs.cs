internal static class ExecutionLogs
{
    internal static bool Hit(JsonObject row) => (bool?)row["cacheHit"] == true;
    internal static string? Kind(JsonObject row) => (string?)row["mnemonic"];

    internal static bool IsTest(string? kind, string? executable) =>
        kind == "TestRunner" && executable?.EndsWith("/test-setup.sh", StringComparison.Ordinal) == true;
    internal static bool IsTest(JsonObject row) =>
        Kind(row) == "TestRunner" && row["commandArgs"] is JsonArray { Count: > 0 } args && IsTest(Kind(row), (string?)args[0]);

    internal static void ExpectArtifactTools(string log, IEnumerable<JsonObject> rows, bool cold, bool remote)
    {
        var byKind = rows.ToLookup(Kind);
        string dotnet = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        void Expect(string name, params string[] arguments)
        {
            var commands = byKind[name];
            string[] expected = [dotnet, .. arguments];
            bool Matches(JsonObject row) => row["commandArgs"] is JsonArray args &&
                args.Take(expected.Length).Select(arg => GetFileName((string)arg!)).SequenceEqual(expected);
            Harness.Require(commands.Any() && commands.All(Matches),
                $"Expected {name} via {string.Join(' ', expected)} in {log}");
        }
        Expect("MSBuildGraph", "ArtifactTools.dll", "graph");
        if (!cold) return;
        foreach (var name in new[] { "MSBuildRunnerBootstrap", "MSBuildGraphBootstrap", "MSBuildSyncBootstrap" })
            Expect(name, "exec", "MSBuild.dll");
        Expect("MSBuildGraphRuntime", "ArtifactTools.dll", "graph-output");
        Expect("MSBuildLayout", "ArtifactTools.dll", "layout");
        Expect("MSBuildSyncPrepare", "ProjectSync.dll", "prepare");
        if (remote) return;
        if (OperatingSystem.IsWindows())
        {
            Expect("MSBuildWindowsLauncher", "ArtifactTools.dll");
            Expect("MSBuildWindowsLauncherRuntime", "ArtifactTools.dll");
        }
        else Expect("MSBuildRunfilesMetadata", "ArtifactTools.dll", "metadata");
    }

    // Execution logs are consecutive JSON documents. Drop large input trees before retaining rows.
    public static IEnumerable<JsonObject> GraphActions(string path, params string[] mnemonics) =>
        ExecutionLog(path, mnemonics, ["mnemonic", "targetLabel", "listedOutputs", "cacheHit", "runner", "status", "metrics"]);

    internal static IEnumerable<JsonObject> ExecutionLog(string path, string[] mnemonics, string[] fields)
    {
        using var stream = File.OpenRead(path);
        var rows = JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(stream, topLevelValues: true).GetAsyncEnumerator();
        try
        {
            while (rows.MoveNextAsync().AsTask().GetAwaiter().GetResult())
            {
                var row = rows.Current;
                if (mnemonics.Length > 0 && !mnemonics.Contains(row.GetProperty("mnemonic").GetString())) continue;
                JsonObject result = new();
                foreach (var key in fields)
                    result[key] = row.TryGetProperty(key, out var item) ? JsonNode.Parse(item.GetRawText()) : null;
                yield return result;
            }
        }
        finally
        {
            rows.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
