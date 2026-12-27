using Microsoft.VisualBasic.FileIO;

internal static partial class Desktop
{
    internal record WpfContract(string[] Managed, string[] Satellites, string[] Cultures, string[] References,
        Dictionary<string, string[]> Native, Map ExcludedCycles);
    record Product(string Group, string Origin, List<string> Paths, string Sha256);
    internal record Owner(string[] Paths, string Sha256);
    record Comparison(string[] Missing, string[] Extra, Dictionary<string, int> Identical, Map Sha256);

    static HashSet<string> Files(string root) => Directory.EnumerateFiles(root, "*", System.IO.SearchOption.AllDirectories)
        .Select(file => Slash(GetRelativePath(root, file))).ToHashSet();

    static Map Csv(string text, string root)
    {
        root = Slash(root).TrimEnd('/');
        Require(Regex.IsMatch(root, @"^(?:[A-Za-z]:/|//[^/]+/[^/]+/)"), "Inventory root must be an absolute Windows path");
        Relative(root.TrimStart('/').Split(':').Last().TrimStart('/'));
        using var reader = new TextFieldParser(new StringReader(text)) { Delimiters = [","], TrimWhiteSpace = false };
        Require(reader.ReadFields() is ["Algorithm", "Hash", "Path"], "Expected Algorithm,Hash,Path inventory header");
        var rows = new Map(StringComparer.OrdinalIgnoreCase);
        while (!reader.EndOfData)
        {
            var fields = reader.ReadFields()!;
            Require(fields.Length == 3, "Malformed inventory row");
            string path = Slash(fields[2]), hash = fields[1].ToLowerInvariant();
            Require(path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase), "Inventory path outside the explicit root: " + path);
            path = Relative(path[(root.Length + 1)..]);
            Require(fields[0].ToUpperInvariant() == "SHA256" && Regex.IsMatch(hash, @"\A[0-9a-f]{64}\z"), "Expected SHA256 entry: " + path);
            Require(rows.TryAdd(path, hash), "Duplicate or case-colliding inventory path: " + path);
        }
        return rows;
    }

    // Both framework packs use the same metadata format. Only WPF includes native files.
    static void VerifyList(string root, bool targeting, IEnumerable<string> members, bool exact)
    {
        string xml = targeting ? "data/FrameworkList.xml" : "data/RuntimeList.xml";
        if (exact) Require(Files(root).SetEquals(members.Append(xml)), "Incorrect pack inventory: " + root);
        var entries = XElement.Load(Combine(root, xml)).Elements().ToArray();
        Require(entries.Select(e => (string?)e.Attribute("Path")).Order(StringComparer.Ordinal).SequenceEqual(members.Order(StringComparer.Ordinal)),
            "Incorrect pack file list: " + xml);
        foreach (var entry in entries)
        {
            string path = (string)entry.Attribute("Path")!;
            bool native = path.StartsWith(Native, StringComparison.Ordinal);
            string? culture = path.StartsWith(Lib, StringComparison.Ordinal) && path[Lib.Length..].Contains('/')
                ? GetFileName(GetDirectoryName(path)) : null;
            Require(entry.Name == "File" && (string?)entry.Attribute("Type") == (native ? "Native" : culture == null ? "Managed" : "Resources")
                && (string?)entry.Attribute("Culture") == culture && (native || (string?)entry.Attribute("AssemblyName") == GetFileNameWithoutExtension(path)),
                "Unexpected file role: " + path);
        }
    }

    static Map VerifiedRuntime(string output)
    {
        var contract = Read<Contract>(Combine(output, "expected-layouts.json"));
        var (_, refs, runtime) = Inventory(DirectRecipe());
        Require(contract.SourceCommit == Commit && contract.References.Keys.ToHashSet().SetEquals(refs)
            && contract.Runtime.Keys.ToHashSet().SetEquals(runtime.Append("source.assets.json")), "Unexpected WinForms source inventory");
        contract.Runtime.Remove("source.assets.json");
        foreach (bool targeting in new[] { true, false })
        {
            string root = Combine(output, targeting ? "forms_packs.ref" : "forms_packs.runtime");
            string prefix = targeting ? Ref : Lib;
            var expected = targeting ? contract.References : contract.Runtime;
            VerifyList(root, targeting, expected.Keys.Select(k => prefix + k), true);
            foreach (var (name, sha) in expected)
                Require(Hash(Regular(root, prefix + name)) == sha, "Incorrect pack digest: " + name);
        }
        return contract.Runtime;
    }

    static object CompareForms(Map rows, string output)
    {
        var owners = Owners(true);
        var groups = new Dictionary<string, List<object>> { ["source"] = [], ["packages"] = [], ["satellites"] = [] };
        foreach (var (path, sha) in VerifiedRuntime(output))
        {
            string name = GetFileNameWithoutExtension(path).Replace(".resources", "");
            string kind = path.Contains('/') ? "satellites" : owners.ContainsKey(name) ? "source" : "packages";
            string folder = owners.GetValueOrDefault(name, "ScratchProject") + "/Release/net11.0/";
            string control = "artifacts/bin/" + folder + (kind == "packages" ? "win-x64/" : "") + path;
            Require(rows.TryGetValue(control, out var value), "Missing control product: " + control);
            groups[kind].Add(new { path, control, identical = value == sha });
        }
        var native = rows.Keys.Where(k => k.Contains("/native/", StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (string path in native)
            Require(!owners.Values.Contains(path.Split('/')[2], StringComparer.OrdinalIgnoreCase), "Unexpected native WinForms control product: " + path);
        return new { controlPaths = rows.Count, controlNativePaths = native, groups };
    }

    const string DncEng = "runtime.win-x64.Microsoft.DotNet.Wpf.DncEng/11.0.0-preview.2.26270.1";
    const string Ijw = "Microsoft.NETCore.App.Host.win-x64/11.0.0-rc.2.26461.115";
    static readonly Dictionary<string, (string Name, string Origin)> NativeOwners = new()
    {
        ["wpfgfx"] = ("wpfgfx_cor3.dll", "source + " + DncEng + "/bilinearspan.lib"),
        ["PenImc"] = ("PenImc_cor3.dll", "source"),
        ["PresentationNative"] = ("PresentationNative_cor3.dll", DncEng),
        ["D3DCompiler"] = ("D3DCompiler_47_cor3.dll", "Windows Kits 10/Redist/D3D/x64"),
        ["VCRuntime"] = ("vcruntime140_cor3.dll", "MSVC/14.52.37025/x64/Microsoft.VC145.CRT")
    };

    static (Dictionary<string, Product> Selected, Map Forbidden) SelectWpf(Map rows, XElement props)
    {
        HashSet<string> Projects(string tag) => props.Elements("PropertyGroup").Elements(tag).First().Value
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
        var owners = Projects("ExternalShippingProjects");
        owners.ExceptWith(Projects("WindowsDesktopSdkProject"));
        owners.Add("PresentationNative");
        var references = Projects("ExternalHandCraftedReferenceProjects");
        var cycles = Projects("CycleBreakerProjects");
        var selected = new Dictionary<string, Product>();
        var forbidden = new Map();
        var satellites = new Dictionary<string, HashSet<string>>();
        foreach (var (path, sha) in rows.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            string[] parts = path.Split('/', 2);
            string owner = parts[0];
            if (cycles.Contains(owner)) { forbidden[sha] = owner; continue; }
            if (!owners.Contains(owner) && !references.Contains(owner)) continue;
            string expected, group, target, origin = "source";
            if (references.Contains(owner))
            {
                string name = owner == "PresentationFramework.Fluent-ref" ? "Fluent" : StripRef(owner);
                target = name + ".dll";
                expected = "Release/net11.0/" + target;
                group = "reference";
            }
            else if (NativeOwners.TryGetValue(owner, out var native))
            {
                target = "native/" + native.Name;
                expected = "x64/Release/" + native.Name;
                origin = native.Origin;
                group = "native";
            }
            else
            {
                const string prefix = "x64/Release/net11.0/";
                if (owner is "DirectWriteForwarder" or "System.Printing" && parts[1] == prefix + "Ijwhost.dll")
                {
                    expected = parts[1];
                    target = "native/Ijwhost.dll";
                    origin = Ijw;
                    group = "native";
                }
                else
                {
                    string culture = parts[1].Split('/')[^2];
                    bool localized = Cultures.Contains(culture) && parts[1].EndsWith("/" + owner + ".resources.dll", StringComparison.Ordinal);
                    if (localized)
                    {
                        satellites.TryAdd(owner, []);
                        satellites[owner].Add(culture);
                    }
                    group = localized ? "satellite" : "managed";
                    string file = localized ? $"{culture}/{owner}.resources.dll" : owner + ".dll";
                    expected = prefix + file;
                    target = "lib/net11.0/" + file;
                }
            }
            Require(parts[1] == expected, "Unexpected control product: " + path);
            if (selected.TryGetValue(target, out var other))
            {
                Require(origin == Ijw && sha == other.Sha256, "Conflicting control copies: " + target);
                other.Paths.Add(path);
            }
            else selected.Add(target, new(group, origin, [path], sha));
        }
        Require(satellites.Values.All(c => c.SetEquals(Cultures)), "Incomplete satellite cultures");
        return (selected, forbidden);
    }

    static string StripRef(string name) => name.EndsWith("-ref", StringComparison.Ordinal) ? name[..^4] : name;
    static WpfContract PackContract(Dictionary<string, Product> selected, Map forbidden)
    {
        string[] OwnersOf(string group) => selected.Values.Where(p => p.Group == group)
            .Select(p => StripRef(p.Paths[0].Split('/')[0])).Distinct().Order(StringComparer.Ordinal).ToArray();
        return new(OwnersOf("managed"), OwnersOf("satellite"), Cultures, OwnersOf("reference"),
            selected.Where(p => p.Value.Group == "native").ToDictionary(p => GetFileName(p.Key), p => p.Value.Paths.Order(StringComparer.Ordinal).ToArray()), forbidden);
    }

    static Comparison CompareWpf(Dictionary<string, Product> selected, Map forbidden, string root, string role, Map? workspaceHashes = null)
    {
        bool workspace = role == "workspace";
        if (workspace) root = Combine(root, "artifacts/bin");
        var expected = new Dictionary<string, Product>();
        foreach (var (target, product) in selected)
            if ((product.Group == "reference") == (role == "references"))
                foreach (string path in workspace ? product.Paths : [target]) expected.Add(path, product);
        var actual = new Map();
        IEnumerable<string> Layout(string directory)
        {
            Require(!File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint), "Unexpected symlink: " + directory);
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                if (Directory.Exists(entry))
                {
                    foreach (string file in Layout(entry)) yield return file;
                }
                else
                {
                    Require(!File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint), "Unexpected symlink: " + entry);
                    if (GetExtension(entry).Equals(".dll", StringComparison.OrdinalIgnoreCase)) yield return Slash(GetRelativePath(root, entry));
                }
            }
        }
        var files = workspace ? expected.Keys.Where(name => File.Exists(Combine(root, name))) : Layout(root);
        foreach (string file in files)
        {
            string hash = Hash(Regular(root, file));
            actual.Add(file, hash);
            Require(!forbidden.ContainsKey(hash), "Control cycle breaker in layout: " + file);
            if (workspaceHashes != null && expected.TryGetValue(file, out var item))
                Require(item.Paths.All(path => workspaceHashes.GetValueOrDefault(path) == hash), "Runtime differs from workspace: " + file);
        }
        if (workspace)
            foreach (var item in selected.Values)
                Require(item.Paths.Where(actual.ContainsKey).Select(p => actual[p]).Distinct().Count() <= 1, "Conflicting workspace copies");
        var identical = actual.Where(p => expected.TryGetValue(p.Key, out var item) && item.Sha256 == p.Value)
            .CountBy(p => expected[p.Key].Group).ToDictionary();
        return new([.. expected.Keys.Except(actual.Keys).Order(StringComparer.Ordinal)], [.. actual.Keys.Except(expected.Keys).Order(StringComparer.Ordinal)], identical, actual);
    }

    static object VerifyPacks(Dictionary<string, Product> selected, Map forbidden, string workspace, string root)
    {
        var receipt = new Dictionary<string, Owner>();
        var matches = new Dictionary<string, int>();
        foreach (bool targeting in new[] { true, false })
        {
            string pack = Combine(root, targeting ? "wpf_packs.ref" : "wpf_packs.runtime");
            var expected = selected.Where(p => (p.Value.Group == "reference") == targeting)
                .ToDictionary(p => (targeting ? Ref : Rid) + p.Key, p => p.Value);
            VerifyList(pack, targeting, expected.Keys, true);
            foreach (var (path, item) in expected)
            {
                string sha = Hash(Regular(pack, path));
                Require(!forbidden.ContainsKey(sha), "Invalid WPF pack member: " + path);
                // Graph references are x64, the pinned control used AnyCPU.
                var owners = item.Paths.Select(p => targeting ? p.Replace("-ref/Release/", "-ref/x64/Release/") : p).Order(StringComparer.Ordinal).ToArray();
                Require(owners.All(owner => Hash(Combine(workspace, "artifacts/bin", owner)) == sha), "WPF pack differs from workspace: " + path);
                receipt.Add(path, new(owners, sha));
                if (sha == item.Sha256) matches[item.Group] = matches.GetValueOrDefault(item.Group) + 1;
            }
        }
        Require(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(receipt, Json), Read<JsonObject>(Combine(root, "wpf_packs.manifest.json"))),
            "Unexpected WPF owner receipt");
        return new { verified = receipt.Count, identical = matches };
    }

    static int CheckInventory(string csv, string source, Map options)
    {
        string shipping = File.ReadAllText(Combine(source, "eng/WpfArcadeSdk/tools/ShippingProjects.props")).ReplaceLineEndings("\n");
        Require(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(shipping))) == "9ebcb14052de714483d24a857f3945c3c5d75bef2805f1b87ac3ee931d654ed8"
            && Hash(csv) == "aedaebc19cd59a0cf653c625ae39d4905c68b57f342de4907f4f74ba9e7d1c74", "Expected pinned WPF shipping projects and run 50550024587 products.csv");
        var (selected, forbidden) = SelectWpf(Csv(File.ReadAllText(csv), "D:/d11/src/artifacts/bin"), XElement.Parse(shipping));
        if (options.TryGetValue("--check-contract", out var path))
            Require(JsonNode.DeepEquals(Read<JsonObject>(path), JsonSerializer.SerializeToNode(PackContract(selected, forbidden), Json)),
                "WPF pack selection differs from the pinned control");
        var comparisons = new Dictionary<string, object>();
        if (options.TryGetValue("--packs", out var packs))
            comparisons["packs"] = VerifyPacks(selected, forbidden, Combine(packs, "graph.graph/workspace"), packs);
        Map? hashes = null;
        foreach (string role in new[] { "workspace", "runtime", "references" })
            if (options.TryGetValue("--" + role, out var root))
            {
                var result = CompareWpf(selected, forbidden, root, role, role == "runtime" ? hashes : null);
                comparisons[role] = result;
                if (role == "workspace") hashes = result.Sha256;
            }
        Print(new { counts = selected.Values.CountBy(p => p.Group).ToDictionary(), excludedCycles = forbidden, control = selected, comparisons });
        return comparisons.Values.OfType<Comparison>().Any(c => c.Missing.Length + c.Extra.Length > 0) ? 1 : 0;
    }
}
