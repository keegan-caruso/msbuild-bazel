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

    // A record is yielded before reading later records, including malformed tails.
    // Keep the full-object reader available to BEP and other JSON stream consumers.
    internal static IEnumerable<JsonObject> Records(string path)
    {
        foreach (var document in Documents(path))
        {
            using (document) yield return JsonNode.Parse(document.RootElement.GetRawText())!.AsObject();
        }
    }

    private static bool TryDocument(byte[] buffer, int offset, int count, bool final,
        out int consumed, out JsonDocument? document)
    {
        var reader = new Utf8JsonReader(buffer.AsSpan(offset, count), final,
            new JsonReaderState(new JsonReaderOptions { AllowMultipleValues = true }));
        document = null;
        if (!reader.Read()) { consumed = checked((int)reader.BytesConsumed); return false; }
        if (!JsonDocument.TryParseValue(ref reader, out document)) { consumed = 0; return false; }
        consumed = checked((int)reader.BytesConsumed);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            throw new JsonException("Expected a JSON object record");
        }
        return true;
    }

    private static IEnumerable<JsonDocument> Documents(string path)
    {
        using var stream = File.OpenRead(path);
        var buffer = new byte[65536];
        int offset = 0, count = 0;
        var final = false;
        while (true)
        {
            if (TryDocument(buffer, offset, count - offset, final, out var consumed, out var document))
            {
                offset += consumed;
                yield return document!;
                continue;
            }
            offset += consumed;
            if (final) yield break;
            count -= offset;
            Buffer.BlockCopy(buffer, offset, buffer, 0, count);
            offset = 0;
            if (count == buffer.Length) Array.Resize(ref buffer, checked(buffer.Length * 2));
            int read = stream.Read(buffer, count, buffer.Length - count);
            count += read;
            final = read == 0;
        }
    }

    internal static IEnumerable<JsonObject> ExecutionLog(string path, string[] mnemonics, string[] fields)
    {
        foreach (var document in Documents(path))
        {
            using (document)
            {
                var row = document.RootElement;
                if (mnemonics.Length > 0 && !mnemonics.Contains(row.GetProperty("mnemonic").GetString())) continue;
                JsonObject result = new();
                foreach (var key in fields)
                    result[key] = row.TryGetProperty(key, out var item) ? JsonNode.Parse(item.GetRawText()) : null;
                yield return result;
            }
        }
    }
}
