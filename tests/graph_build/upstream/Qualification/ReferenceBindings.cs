internal static partial class Program
{
    // Logical paths in the serialized raw reference inventory.
    const string Stable = "/__rules_msbuild_graph/output/workspace";
    const string StableSdk = "/__rules_msbuild_graph/sdk";

    static string WorkspacePath(string path)
    {
        const string prefix = Stable + "/";
        Require(path.StartsWith(prefix, StringComparison.Ordinal), "External runtime product: " + path);
        var relative = path[prefix.Length..];
        Require(!relative.Contains('\\') && relative.Split('/').All(p => p is not ("" or "." or "..")), "Invalid runtime product: " + path);
        return relative;
    }

    // Derive the compiler inputs and copy destinations selected by a pinned raw Build.
    // Consumers still review these bindings before passing them back to ProjectSync.
    static void ReferenceBindings(ParsedOptions options)
    {
        var args = options.Arguments(3);
        var contract = Read(args[0]);
        var inventory = JsonNode.Parse(File.ReadAllBytes(args[1]))!.AsArray();
        var nodes = inventory.Cast<JsonNode>().ToDictionary(node => node.Text("key"));
        Require(nodes.Count == 543 && contract.Text("SdkVersion") == RuntimePins.SdkVersion, "Unexpected graph or SDK");
        var managed = nodes.Where(p => p.Value["values"]!.Text("TargetPath") != "" &&
            p.Value["values"]!.Text("IsCrossTargetingBuild") != "true").ToDictionary();
        Require(managed.Count == 481, "Expected 481 compiled nodes");
        var products = managed.ToDictionary(p => WorkspacePath(p.Value["values"]!.Text("TargetPath")), p => p.Key);
        var declared = SourceInputs(contract);
        Dictionary<string, HashSet<string>> closures = [];
        HashSet<string> Closure(string key)
        {
            if (closures.TryGetValue(key, out var cached)) return cached;
            HashSet<string> found = [];
            Queue<string> pending = new(nodes[key].Strings("dependencies"));
            while (pending.TryDequeue(out var child))
                if (found.Add(child))
                    foreach (var dependency in nodes[child].Strings("dependencies")) pending.Enqueue(dependency);
            closures.Add(key, found);
            return found;
        }
        Dictionary<string, string> selected = [];
        int advertisedContracts = 0, compilerInputs = 0, implementationCompilerEdges = 0;
        foreach (var (key, row) in managed)
        {
            var values = row["values"]!;
            var target = values.Text("TargetPath");
            var advertised = row["targets"]!.AsObject().SelectMany(pair => pair.Value!.AsArray())
                .Where(item => item!.Text("path") == target && !string.IsNullOrEmpty((string?)item!["referenceAssembly"]))
                .Select(item => item!.Text("referenceAssembly")).ToHashSet();
            if (advertised.Count == 0 && values.Text("AnnotateTargetPathWithContract") == "true")
                advertised.UnionWith(row["items"]!["ResolvedMatchingContract"]!.AsArray().Select(item => item!.Text("path")));
            Require(advertised.Count <= 1, "Ambiguous advertised contract: " + key);
            var artifact = WorkspacePath(advertised.SingleOrDefault() ?? target);
            Require(products.TryGetValue(artifact, out var owner) && (owner == key || Closure(key).Contains(owner)), "Unowned contract: " + artifact);
            selected.Add(key, artifact);
            if (artifact != WorkspacePath(target)) advertisedContracts++;
        }
        SortedDictionary<string, List<object>> reviewed = new(StringComparer.Ordinal);
        foreach (var (key, row) in managed)
        {
            var project = row.Text("project");
            var values = row["values"]!;
            var variant = Variants(contract["Projects"]![project]!).First(v =>
                v["Properties"]?.AsObject().All(p => ((string?)row["properties"]![p.Key] ?? "") == (string?)p.Value) ?? true);
            var children = Closure(key);
            HashSet<string> actual = [];
            foreach (var item in row["items"]!["ReferencePathWithRefAssemblies"]!.AsArray())
            {
                var path = item!.Text("path");
                if (path.StartsWith(StableSdk + "/", StringComparison.Ordinal)) continue;
                var relative = WorkspacePath(path);
                if (products.TryGetValue(relative, out var producer))
                {
                    Require(children.Contains(producer), "Compiler product outside dependencies: " + relative);
                    actual.Add(relative);
                }
                else Require(declared.Contains(relative) || relative.StartsWith(".nuget/", StringComparison.Ordinal),
                    "Unaccounted compiler input: " + relative);
            }
            var overrides = variant["CompilerReferences"]?.AsObject().ToDictionary(p => p.Key, p => (string)p.Value!) ?? [];
            var choices = actual.ToLookup(GetFileName);
            var dependencies = children.Where(managed.ContainsKey).ToLookup(child => managed[child].Text("project"));
            foreach (var group in dependencies)
            foreach (var producer in group)
            {
                var path = choices[GetFileName(managed[producer]["values"]!.Text("TargetPath"))].SingleOrDefault();
                if (path == null || !group.Any(other => products[path] == other || Closure(other).Contains(products[path]))) continue;
                Require(!overrides.TryGetValue(group.Key, out var old) || old == path, "Conflicting consumer selection: " + group.Key);
                overrides[group.Key] = path;
            }
            Require(actual.SetEquals(overrides.Values), "Incomplete or stale SDK compiler inputs: " + key);
            compilerInputs += actual.Count;
            foreach (var item in row["authoredReferences"]!.AsArray())
            {
                if (!item!.Text("skipReferenceAssembly").Equals("true", StringComparison.OrdinalIgnoreCase)) continue;
                var name = item!.Text("path");
                Require(overrides.TryGetValue(name, out var binding) && actual.Contains(binding) && nodes[products[binding]].Text("project") == name,
                    "Unbound implementation compiler input: " + name);
                implementationCompilerEdges++;
            }
            var implementations = variant.Strings("ImplementationDependencies").ToHashSet();
            Require(implementations.IsSubsetOf(row.Strings("dependencies").Select(child => nodes[child].Text("project"))),
                "Unknown implementation dependency: " + key);
            var copies = variant["DependencyCopies"]?.AsObject().ToDictionary(p => p.Key, p => (string)p.Value!) ?? [];
            HashSet<string> destinations = [GetDirectoryName(WorkspacePath(values.Text("TargetPath")))!];
            var publish = values.Text("PublishDir");
            if (publish != "")
            {
                if (!publish.StartsWith('/')) publish = Stable + "/" + Combine(GetDirectoryName(project)!, publish);
                destinations.Add(WorkspacePath(publish.TrimEnd('/')));
            }
            foreach (var item in row["items"]!["ReferenceCopyLocalPaths"]!.AsArray())
            {
                var path = item!.Text("path");
                if (!path.StartsWith(Stable + "/", StringComparison.Ordinal)) continue;
                var relative = WorkspacePath(path);
                var dll = ChangeExtension(relative, ".dll");
                var ext = GetExtension(relative);
                bool package = relative.StartsWith(".nuget/", StringComparison.Ordinal) && ext is ".dll" or ".pdb" or ".xml";
                if (!package && (!products.TryGetValue(dll, out var child) || !children.Contains(child))) continue;
                foreach (var suffix in package ? new[] { ext } : [".dll", ".pdb", ".xml"])
                foreach (var directory in destinations)
                {
                    var source = ChangeExtension(dll, suffix);
                    copies[directory + "/" + GetFileName(source)] = source;
                }
            }
            if (!reviewed.ContainsKey(project)) reviewed[project] = [];
            reviewed[project].Add(new
            {
                properties = variant["Properties"] ?? new JsonObject(), framework = values.Text("TargetFramework"),
                bindings = new
                {
                    referenceBoundary = true, compilerReference = selected[key], compilerReferences = overrides, compilerReferencesComplete = true,
                    implementationDependencies = implementations.Order(StringComparer.Ordinal), dependencyCopies = copies,
                },
            });
        }
        Require(advertisedContracts == 233 && implementationCompilerEdges == 13, "Unexpected contract or implementation edge counts");
        Write(args[2], new
        {
            sdkVersion = contract.Text("SdkVersion"), configuredNodes = nodes.Count, compiledNodes = managed.Count,
            compilerInputs, advertisedContracts, implementationCompilerEdges, projects = reviewed,
        });
        Console.WriteLine($"Bound all {managed.Count} managed configurations; SDK choices retained");
    }
}
