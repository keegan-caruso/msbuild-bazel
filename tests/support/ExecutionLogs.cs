internal static class ExecutionLogs
{
    internal static bool Hit(JsonObject row) => (bool?)row["cacheHit"] == true;
    internal static string? Kind(JsonObject row) => (string?)row["mnemonic"];

    internal static bool IsTest(string? kind, string? executable) =>
        kind == "TestRunner" && executable?.EndsWith("/test-setup.sh", StringComparison.Ordinal) == true;
    internal static bool IsTest(JsonObject row) =>
        Kind(row) == "TestRunner" && row["commandArgs"] is JsonArray { Count: > 0 } args && IsTest(Kind(row), (string?)args[0]);

    // Native bundle checks compare logical tool names. Remote execution checks the exact platform filename.
    internal static void ExpectNativeTools(string log, IEnumerable<JsonObject> rows, string launcher, bool cold, bool remote)
    {
        var byKind = rows.ToLookup(Kind);
        void Expect(string name, string? tool)
        {
            var commands = byKind[name];
            string? Executable(JsonObject row)
            {
                var path = (string)row["commandArgs"]![0]!;
                return remote ? GetFileName(path) : GetFileNameWithoutExtension(path);
            }
            Harness.Require(tool == null ? !commands.Any() : commands.Any() && commands.All(row => Executable(row) == tool),
                $"Unexpected execution of {name}, expected {tool ?? "none"} in {log}");
        }
        Expect("MSBuildGraph", launcher);
        Expect("MSBuildRunnerBootstrap", null);
        if (!cold) return;
        bool windows = OperatingSystem.IsWindows();
        string suffix = windows && remote ? ".exe" : "";
        Expect("MSBuildGraphRuntime", "ArtifactTools" + suffix);
        Expect("MSBuildGraphBootstrap", "dotnet" + suffix);
        Expect("MSBuildSyncBootstrap", "dotnet" + suffix);
        Expect("MSBuildLayout", "ArtifactTools" + suffix);
        if (remote && windows) Expect("DotnetSdkRuntime", launcher);
        if (remote) return;
        Expect("DotnetSdkRuntime", windows && launcher == "BuildLauncher" ? launcher : null);
        if (windows)
        {
            Expect("MSBuildNativeLauncher", launcher);
            Expect("MSBuildSyncPrepare", "dotnet");
            Expect("MSBuildShellLauncher", null);
        }
        else Expect("MSBuildRunfilesMetadata", launcher);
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
