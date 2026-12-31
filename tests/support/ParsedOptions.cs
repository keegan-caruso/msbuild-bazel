// Commands with an explicit option schema can validate every argument up front.
internal sealed class ParsedOptions
{
    readonly Dictionary<string, List<string>> values = [];
    readonly List<string> positional = [];

    public ParsedOptions(IEnumerable<string> args, string usage, string? valueOptions = null)
    {
        // Usage strings allow positional arguments and repeated options. Commands
        // with separate flag and value lists accept each option at most once.
        bool strict = valueOptions != null;
        var names = (usage + " " + valueOptions).Split(' ', '[', ']');
        using var iterator = args.GetEnumerator();
        while (iterator.MoveNext())
        {
            string arg = iterator.Current;
            if (!strict && !arg.StartsWith("--", StringComparison.Ordinal)) { positional.Add(arg); continue; }
            var parts = arg.Split('=', 2);
            string key = parts[0];
            Harness.Require(key.StartsWith("--", StringComparison.Ordinal) && names.Contains(key), $"Unknown option {key}");
            bool flag = strict ? usage.Split(' ').Contains(key) : usage.Contains(key + "]");
            Harness.Require(!flag || parts.Length == 1, "Unexpected flag value: " + key);
            if (!values.TryGetValue(key, out var entries)) values.Add(key, entries = []);
            else if (strict) throw new ArgumentException("Duplicate option " + key);
            entries.Add(flag ? "true" : parts.Length == 2 ? parts[1] :
                iterator.MoveNext() ? iterator.Current : throw new ArgumentException("Missing value for " + key));
        }
    }

    public string[] Arguments(int count)
    {
        Harness.Require(positional.Count == count, $"Expected {count} positional arguments");
        return positional.ToArray();
    }

    public string? Get(string key) => values.GetValueOrDefault(key)?.Single();
    public List<string> Many(string key) => values.GetValueOrDefault(key) ?? [];
    public string this[string key] => Get(key) ?? throw new ArgumentException($"Missing {key}");
    public bool Has(string key) => values.ContainsKey(key);
}
