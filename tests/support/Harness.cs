global using System.Diagnostics;
global using System.Text.Json;
global using System.Text.Json.Nodes;
global using static System.IO.Path;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Encodings.Web;

internal static class Harness
{
    internal static string TestRoot => Environment.GetEnvironmentVariable("RULES_MSBUILD_TEST_ROOT") ?? Environment.CurrentDirectory;
    internal static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
    internal static string Env(string name, string fallback) => Env(name) ?? fallback;
    internal static readonly JsonSerializerOptions Format = new() { WriteIndented = true };
    static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    internal static string Literal(object value) => JsonSerializer.Serialize(value, Plain);
    internal static JsonNode ReadNode(string path) => JsonNode.Parse(File.ReadAllBytes(path))!;
    internal static JsonObject Read(string path) => ReadNode(path).AsObject();
    internal static void Write(string path, object value) => File.WriteAllText(path, JsonSerializer.Serialize(value, Format) + "\n");

    internal static void Require([DoesNotReturnIf(false)] bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }

    internal static void Reject(Action action) => Reject(action, "");
    internal static void Reject(Action action, string message, StringComparison comparison = StringComparison.Ordinal)
    {
        try { action(); }
        catch (InvalidDataException error) when (error.Message.Contains(message, comparison)) { return; }
        throw new InvalidOperationException("Expected rejection: " + message);
    }

    internal static string JsonDigest(JsonNode node) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(node)));

    internal static JsonObject ReadMapping(string path)
    {
        var mapping = Read(path);
        var inputs = mapping["defaultInputs"]!.AsArray();
        mapping.Remove("defaultInputs");
        foreach (var (_, document) in mapping["projectDefaults"]!["documents"]!.AsObject())
            document!["inputs"] ??= inputs.DeepClone();
        return mapping;
    }

    internal static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    internal static string? Option(List<string> args, string key)
    {
        int index = args.FindIndex(x => x == key || x.StartsWith(key + "=", StringComparison.Ordinal));
        if (index < 0) return null;
        bool separate = args[index] == key;
        if (separate && (index + 1 == args.Count || args[index + 1].StartsWith("--", StringComparison.Ordinal)))
            throw new ArgumentException("Missing value for " + key);
        string value = separate ? args[index + 1] : args[index][(key.Length + 1)..];
        args.RemoveRange(index, separate ? 2 : 1);
        return value;
    }

    internal sealed class Options(string[] arguments)
    {
        readonly List<string> remaining = [.. arguments];
        public bool Flag(string name) => remaining.Remove("--" + name);
        public string? Value(string name) => Option(remaining, "--" + name);

        public string Required(string name) => Value(name) ?? throw new ArgumentException("Missing --" + name);

        public IEnumerable<string> Values(string name)
        {
            while (Value(name) is string value) yield return value;
        }

        public string[] Many(string name)
        {
            int index = remaining.IndexOf("--" + name);
            if (index < 0) return [.. Values(name)];
            string[] items = [.. remaining.Skip(index + 1).TakeWhile(x => !x.StartsWith("--", StringComparison.Ordinal))];
            Require(items.Length > 0, "Missing values for --" + name);
            remaining.RemoveRange(index, items.Length + 1);
            return items;
        }

        public int? Positive(string name) => Value(name) is string value
            ? int.TryParse(value, out var n) && n > 0 ? n : throw new ArgumentException("--" + name + " must be positive")
            : null;

        public string[] Paths(int count)
        {
            if (remaining.Count != count || remaining.Any(x => x.StartsWith("--", StringComparison.Ordinal)))
                throw new ArgumentException($"Expected {count} paths, got {string.Join(' ', remaining)}");
            return remaining.Select(GetFullPath).ToArray();
        }
    }

    // ProjectSync emits this string-only dictionary as one line.
    internal static JsonObject ProjectOutputs(string root)
    {
        const string prefix = "project_outputs = ";
        var line = File.ReadLines(Combine(root, "graph.generated.bzl")).Select(s => s.Trim())
            .Single(s => s.StartsWith(prefix, StringComparison.Ordinal));
        return JsonNode.Parse(line[prefix.Length..].TrimEnd(','))!.AsObject();
    }
}
