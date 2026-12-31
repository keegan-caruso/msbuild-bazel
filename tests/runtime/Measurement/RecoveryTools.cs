using System.Security.Cryptography;
using System.Text;

internal static class RecoveryTools
{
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
}
