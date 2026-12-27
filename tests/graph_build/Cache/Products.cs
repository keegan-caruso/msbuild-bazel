using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using static System.IO.Path;

// Shared by qualification and the independent raw/runtime test controls.
internal static class Products
{
    static void Check(bool ok, string error)
    {
        if (!ok) throw new InvalidDataException(error);
    }

    static IEnumerable<JsonObject> Configurations(JsonObject project) =>
        project["Configurations"]?.AsArray().Select(config => config!.AsObject()) ?? [];

    static JsonObject Variant(JsonObject contract, string project, JsonNode properties)
    {
        var declaration = contract["Projects"]![project]!.AsObject();
        return Configurations(declaration).DefaultIfEmpty(declaration)
            .First(v => JsonNode.DeepEquals(v["Properties"] ?? new JsonObject(), properties));
    }

    internal static JsonObject Fingerprint(string path)
    {
        using var stream = File.OpenRead(path);
        return new JsonObject
        {
            ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(stream)),
            ["mode"] = OperatingSystem.IsWindows() ? 420 : (int)File.GetUnixFileMode(path) & 511,
        };
    }

    // Record every directory, link target and permission bit. Only Bazel-created
    // root convenience links may be excluded from the audited input closure.
    internal static JsonObject Tree(string root, bool inputs = false, HashSet<string>? outputs = null)
    {
        var result = new JsonObject();
        HashSet<string> convenience = ["bazel-bin", "bazel-out", "bazel-testlogs", "bazel-" + GetFileName(root)];
        void Visit(string dir)
        {
            foreach (var file in new DirectoryInfo(dir).EnumerateFileSystemInfos().OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                if (dir == root && outputs != null && !outputs.Contains(file.Name)) continue;
                string key = GetRelativePath(root, file.FullName);
                if (inputs)
                {
                    if (file.LinkTarget != null && convenience.Contains(key)) continue;
                    Check(file.LinkTarget == null && file.Name is not ("bin" or "obj" or ".nuget" or ".graph-tools"),
                        "Workspace contains links or outputs: " + key);
                }
                if (file.LinkTarget is string link) result[key] = new JsonObject { ["link"] = link };
                else if (file is DirectoryInfo)
                {
                    result[key] = new JsonObject
                    {
                        ["directory"] = true, ["mode"] = OperatingSystem.IsWindows() ? 511 : (int)file.UnixFileMode & 511,
                    };
                    Visit(file.FullName);
                }
                else result[key] = Fingerprint(file.FullName);
            }
        }
        Visit(root);
        return result;
    }

    internal static JsonObject Capture(string workspace, JsonObject contract, bool compiledOnly = true)
    {
        HashSet<string> files = [], directories = [], states = [];
        foreach (var (project, value) in contract["Projects"]!.AsObject())
        {
            var node = value!.AsObject();
            foreach (var variant in Configurations(node).DefaultIfEmpty(node))
            {
                files.UnionWith(Paths(variant, "OutputFiles"));
                foreach (var directory in Paths(variant, "OutputDirectories"))
                {
                    directories.Add(directory);
                    if (directory.StartsWith("artifacts/obj/", StringComparison.Ordinal))
                        states.Add(directory + "/" + GetFileName(project) + ".GenerateResource.cache");
                }
            }
        }
        var roots = new List<string> { workspace };
        var parent = GetDirectoryName(workspace)!;
        if (GetFileName(workspace) == "workspace" && parent.EndsWith(".graph", StringComparison.Ordinal))
            roots.Add(Combine(parent, "intermediates"));
        var outputs = new JsonObject();
        foreach (var root in roots)
        {
            var paths = files.Select(path => Combine(root, path)).ToHashSet();
            foreach (var directory in directories)
            {
                var dir = Combine(root, directory);
                if (Directory.Exists(dir)) paths.UnionWith(Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories));
            }
            foreach (var path in paths.Where(File.Exists))
            {
                var relative = GetRelativePath(root, path);
                if (compiledOnly)
                {
                    if (GetExtension(path) is not (".dll" or ".pdb" or ".resources")) continue;
                    if (relative.StartsWith("artifacts/obj/", StringComparison.Ordinal) && relative.Contains("/PreTrim/")) continue;
                }
                else if (path.EndsWith(".AssemblyReference.cache", StringComparison.Ordinal) ||
                         states.Contains(relative) && !files.Contains(relative)) continue;
                outputs.Add(relative, Fingerprint(path));
            }
        }
        return outputs;
    }

    static IEnumerable<string> Paths(JsonNode node, string key) =>
        node[key]?.AsArray().Select(x => x!.GetValue<string>()) ?? [];

    // Revert only reviewed compiler/cache bindings before comparing raw semantics.
    internal static void Normalize(JsonObject contract, JsonObject previous, JsonObject references)
    {
        Check(JsonNode.DeepEquals(references["sdkVersion"], contract["SdkVersion"]), "SDK version mismatch");
        int selected = 0;
        foreach (var (project, configurations) in references["projects"]!.AsObject())
        foreach (var config in configurations!.AsArray())
        {
            var variant = Variant(contract, project, config!["properties"]!);
            var old = Variant(previous, project, config["properties"]!);
            var bindings = config["bindings"]!.AsObject();
            Check(variant["OutputDirectories"]!.AsArray().Count != 0, "Noncompilation binding: " + project);
            foreach (var field in new[] { "ReferenceBoundary", "CompilerReference", "CompilerReferences", "CompilerReferencesComplete", "ImplementationDependencies" })
            {
                var name = JsonNamingPolicy.CamelCase.ConvertName(field);
                if (field == "CompilerReferencesComplete" && !variant.ContainsKey(field) && !bindings.ContainsKey(name)) continue;
                Check(variant.ContainsKey(field) && bindings.ContainsKey(name) && JsonNode.DeepEquals(variant[field], bindings[name]),
                    $"Unexpected cache binding: {project} {field}");
                if (old.ContainsKey(field)) variant[field] = old[field]?.DeepClone();
                else variant.Remove(field);
            }
            foreach (var (name, path) in bindings["dependencyCopies"]!.AsObject())
                Check(JsonNode.DeepEquals(variant["DependencyCopies"]![name], path), "Missing selected copy: " + project);
            variant["DependencyCopies"] = old["DependencyCopies"]?.DeepClone() ?? new JsonObject();
            selected++;
        }
        Check(selected == 481 && references["compiledNodes"]!.GetValue<int>() == selected, "Expected 481 selected nodes");
    }

    internal static void Validate(JsonObject contract, string rawResults, JsonObject? bindings = null)
    {
        var previous = JsonNode.Parse(File.ReadAllBytes(Combine(rawResults, "raw-workspace/graph.generated.json")))!.AsObject();
        var inventory = JsonNode.Parse(File.ReadAllBytes(Combine(rawResults, "binplace.json")))!.AsObject();
        var candidate = contract.DeepClone().AsObject();
        if (bindings != null) Normalize(candidate, previous, bindings);
        foreach (var (path, project) in candidate["Projects"]!.AsObject())
        {
            var old = previous["Projects"]![path]!.AsObject();
            var variants = Configurations(project!.AsObject()).Prepend(project.AsObject());
            foreach (var (variant, original) in variants.Zip(Configurations(old).Prepend(old)))
            {
                var before = Paths(original, "OutputFiles").ToHashSet();
                var after = Paths(variant, "OutputFiles").ToHashSet();
                Check(before.IsSubsetOf(after), "Removed output ownership: " + path);
                original.Remove("OutputFiles");
                variant.Remove("OutputFiles");
                after.ExceptWith(before);
                if (after.Count == 0) continue;
                var frameworks = inventory[path]!.AsObject();
                var framework = variant["Properties"]?["TargetFramework"]?.GetValue<string>() ?? frameworks.Single().Key;
                Check(after.IsSubsetOf(Paths(frameworks, framework)), $"Unreviewed output ownership change: {path} {framework}");
            }
        }
        Check(JsonNode.DeepEquals(previous, candidate), "Raw semantic contract differs");
    }
}
