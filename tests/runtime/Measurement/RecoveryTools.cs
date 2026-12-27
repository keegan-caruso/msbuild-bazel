using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class RecoveryTools
{
    public static ProcessStartInfo Bazel(string root, string workspace, IEnumerable<string> args)
    {
        static string? Env(string key) => Environment.GetEnvironmentVariable(key) is { Length: > 0 } s ? s : null;
        var executable = Env("RULES_MSBUILD_BAZEL") ?? Env("RULES_MSBUILD_BAZELISK") ?? "bazelisk";
        var command = new ProcessStartInfo(executable) { WorkingDirectory = workspace };
        string[] arguments = args.ToArray();
        if (arguments.FirstOrDefault() != "--version")
        {
            var mode = Env("RULES_MSBUILD_BAZEL_MODE") ?? "server";
            if (mode is not ("server" or "batch")) throw new ArgumentException("Expected server or batch mode");
            if (mode == "batch" && !arguments.TakeWhile(a => a != "--").Contains("--batch"))
                command.ArgumentList.Add("--batch");
        }
        foreach (var argument in arguments) command.ArgumentList.Add(argument);
        command.Environment["USE_BAZEL_VERSION"] = Env("USE_BAZEL_VERSION") ?? File.ReadAllText(Path.Combine(root, ".bazelversion")).Trim();
        return command;
    }

    // Preserve BOMs and line endings. Only the unique reviewed anchor may change.
    public static Dictionary<string, byte[]> EditedSources(Dictionary<string, byte[]> originals, JsonObject mutation, string kind, string token)
    {
        if (kind is not ("body" or "api") || token.Length == 0 || token.Any(c => !char.IsLetterOrDigit(c) && c is not ('-' or '_')))
            throw new ArgumentException("Expected a body or API edit with an alphanumeric token (- and _ allowed)");
        var edits = new Dictionary<string, byte[]>();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        var value = 100000 + (hash[0] << 16) + (hash[1] << 8) + hash[2];
        var addition = Encoding.UTF8.GetBytes(kind == "body"
            ? $"\n            GC.KeepAlive(\"runtime-demo-{token}\");"
            : $"\n        /// <summary>CI edit control.</summary>\n        public const int RuntimeCiProbe = {value};");
        foreach (string field in kind == "body" ? new[] { "implementation" } : ["implementation", "reference"])
        {
            var name = (string)mutation[field]!;
            var anchor = Encoding.UTF8.GetBytes((string)mutation[(kind == "body" ? "body" : field) + "Anchor"]!);
            var bytes = originals[name].AsSpan();
            int start = bytes.IndexOf(anchor);
            if (anchor.Length == 0 || start < 0 || bytes[(start + 1)..].IndexOf(anchor) >= 0)
                throw new InvalidDataException($"Expected exactly one edit anchor in {name}");
            int position = start + anchor.Length;
            edits.Add(name, [.. bytes[..position], .. addition, .. bytes[position..]]);
        }
        return edits;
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
