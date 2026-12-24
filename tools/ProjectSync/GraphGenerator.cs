using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Build.Evaluation;

namespace RulesMSBuild.ProjectSync;

// Package build logic is evaluated only through an explicit offline-restore opt-in.
// Authored targets require reviewed document contracts and declared task inputs.
internal static class GraphGenerator
{
    internal static void ValidateToolProperty(string name, Dictionary<string, string> properties)
    {
        System.Xml.XmlConvert.VerifyNCName(name);
        if (name.StartsWith("MSBuild", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Restore", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("_Bazel", StringComparison.OrdinalIgnoreCase) || name.Equals("PathMap", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UseSharedCompilation", StringComparison.OrdinalIgnoreCase) || name.Equals("NetCoreSdkRoot", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("NETCoreSdkBundledVersionsProps", StringComparison.OrdinalIgnoreCase) || name.Equals("DOTNET_HOST_PATH", StringComparison.OrdinalIgnoreCase) ||
            properties.ContainsKey(name))
        {
            throw new InvalidDataException("Reserved or conflicting graph tool property: " + name);
        }
    }

    internal static void Run(
        string root,
        string sdk,
        string[] entries,
        bool check,
        string outputRoot,
        string configuration = "Release",
        string framework = "",
        WorkspaceView? view = null,
        bool packageBuild = false,
        string[]? packageInputs = null,
        GraphMappings? mappings = null,
        bool resolveReferences = false,
        string? publicationRoot = null,
        bool singleNode = false,
        bool partitionReport = false,
        IReadOnlySet<string>? declaredSources = null,
        bool inferReferences = false)
    {
        if (resolveReferences && !packageBuild)
        {
            throw new InvalidDataException("Resolving compiler references requires --package-build for private offline Restore and qualification Build");
        }
        mappings ??= new GraphMappings(null);
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        sdk = Path.TrimEndingDirectorySeparator(sdk);
        var sdkRoot = Path.GetDirectoryName(Path.GetDirectoryName(sdk))!;
        var properties = new Dictionary<string, string>(mappings.Properties, StringComparer.OrdinalIgnoreCase) { ["Configuration"] = configuration };
        if (framework.Length != 0)
        {
            properties["TargetFramework"] = framework;
        }
        GraphEntryProperties.Validate(entries, mappings.EntryProperties, (view?.GraphToolProperties ?? []).Keys);
        if (!packageBuild && mappings.CppCliHelpers.Count != 0)
        {
            throw new InvalidDataException("C++/CLI helper mappings require --package-build for locked offline Restore");
        }
        var solution = GraphSolutions.Validate(root, entries, properties.Keys.Concat(mappings.EntryProperties.Values.SelectMany(values => values.Keys)).Concat((view?.GraphToolProperties ?? []).Keys));
        using var restored = packageBuild ? new GraphEvaluationWorkspace(root, sdk, entries, properties,
            view ?? throw new InvalidDataException("Package build sync requires declared package inputs"), view?.GraphToolProperties, mappings, singleNode) : null;
        if (restored is not null)
        {
            root = restored.Root;
        }

        using var collection = new ProjectCollection();
        var evaluated = GraphEvaluation.Evaluate(
            collection, root, sdk, sdkRoot, entries, solution, properties, view, packageBuild,
            mappings, restored, resolveReferences, declaredSources, inferReferences);
        var qualified = GraphBoundaryAnalysis.Analyze(
            evaluated, collection, outputRoot, view, packageInputs, mappings, resolveReferences,
            singleNode, declaredSources, inferReferences);
        var contractData = BuildContract(evaluated, qualified, view, mappings);
        var emission = GraphStarlarkEmitter.Emit(
            evaluated, qualified, contractData, outputRoot, view, mappings, partitionReport,
            declaredSources, inferReferences);
        var contract = contractData.ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }) + "\n";
        Publish(publicationRoot ?? outputRoot, check, contract, emission.Text);
        if (partitionReport)
        {
            PartitionGraph.Report(emission.PartitionGraph, emission.Plan);
        }
    }

    private static JsonNode BuildContract(
        EvaluatedGraph evaluated,
        AnalyzedGraph qualified,
        WorkspaceView? view,
        GraphMappings mappings)
    {
        var graph = evaluated.Graph;
        var contractData = JsonSerializer.SerializeToNode(new
        {
            GeneratedBy = "ProjectSync",
            Version = graph.ProjectNodes.Any(node => mappings.ForProject(evaluated.Relative(node.ProjectInstance.FullPath),
                node.ProjectInstance.GetPropertyValue("TargetFramework")).ReferenceBoundary == true || qualified.ImplementationDependencies[node].Length != 0) ? 3 : 2,
            Entry = evaluated.Entry,
            Entries = evaluated.Entries,
            SdkVersion = Path.GetFileName(evaluated.Sdk),
            Properties = evaluated.Properties,
            ToolProperties = view?.GraphToolProperties ?? [],
            SharedInputs = qualified.Shared,
            PackageDigests = view?.GraphPackageDigests() ?? [],
            DefinitionDigests = evaluated.Definitions.Keys.Order(StringComparer.Ordinal).ToDictionary(path => path,
                path => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(evaluated.Root, path))))),
            Projects = qualified.Declarations
        })!;
        if (qualified.Restore is not null)
        {
            contractData["Restore"] = JsonSerializer.SerializeToNode(qualified.Restore);
        }
        if (mappings.CppCliHelpers.Count != 0)
        {
            if (qualified.Restore is not null || mappings.Partitioning is not null)
            {
                throw new InvalidDataException("C++/CLI helper graphs require a whole graph action without prepared or partitioned Restore");
            }
            contractData["CppCliHelpers"] = JsonSerializer.SerializeToNode(mappings.CppCliHelpers.ToDictionary(pair => pair.Key, pair => new
            {
                pair.Value.Project,
                pair.Value.Sha256,
                pair.Value.TargetFramework,
                pair.Value.RuntimeIdentifier,
                AssetsDirectory = evaluated.Restored!.HelperAssetsDirectories[pair.Key],
                ReferenceCaches = evaluated.Restored.HelperReferenceCaches[pair.Key]
            }));
        }
        if (qualified.InputDirectories.Length != 0)
        {
            contractData["Version"] = 4;
            contractData["InputDirectories"] = JsonSerializer.SerializeToNode(qualified.InputDirectories);
        }
        if (qualified.TemporaryDirectories.Length != 0)
        {
            contractData["Version"] = 5;
            contractData["TemporaryDirectories"] = JsonSerializer.SerializeToNode(qualified.TemporaryDirectories);
        }
        if (mappings.EntryProperties.Count != 0)
        {
            contractData["Version"] = 6;
            contractData["EntryProperties"] = JsonSerializer.SerializeToNode(mappings.EntryProperties);
        }
        if (graph.ProjectNodes.Any(node => mappings.ForProject(evaluated.Relative(node.ProjectInstance.FullPath), node.ProjectInstance.GetPropertyValue("TargetFramework")).CompilerReference is not null))
        {
            contractData["Version"] = 7;
        }
        if (graph.ProjectNodes.Any(node => mappings.ForProject(evaluated.Relative(node.ProjectInstance.FullPath), node.ProjectInstance.GetPropertyValue("TargetFramework")).CompilerReferences.Count != 0))
        {
            contractData["Version"] = 8;
        }
        if (qualified.Resolved?.Count > 0 || graph.ProjectNodes.Any(node => mappings.ForProject(evaluated.Relative(node.ProjectInstance.FullPath), node.ProjectInstance.GetPropertyValue("TargetFramework")).CompilerReferencesComplete))
        {
            contractData["Version"] = 10;
        }
        if (qualified.DynamicPatterns.Length != 0)
        {
            contractData["Version"] = 11;
        }
        if (view?.InputTrees.Count > 0)
        {
            contractData["Version"] = 12;
            contractData["InputTrees"] = JsonSerializer.SerializeToNode(view.InputTrees);
        }
        if (view?.HasBuildInputs == true)
        {
            contractData["Version"] = 13;
        }
        foreach (var project in contractData["Projects"]!.AsObject().Select(pair => pair.Value!))
        {
            foreach (var declaration in project["Configurations"]!.AsArray().Select(value => value!.AsObject()))
            {
                if (declaration["PackOutputFiles"]!.AsArray().Count == 0)
                {
                    declaration.Remove("PackOutputFiles");
                }
                if (declaration["PublishDirectory"] is null)
                {
                    declaration.Remove("PublishDirectory");
                }
                if (declaration["CompileGlobs"]!.AsArray().Count == 0)
                {
                    declaration.Remove("CompileGlobs");
                }
                if (!declaration["CompilerReferencesComplete"]!.GetValue<bool>())
                {
                    declaration.Remove("CompilerReferencesComplete");
                }
            }
        }
        return contractData;
    }

    private static string DescribeChange(JsonElement before, JsonElement after, string path = "")
    {
        if (before.ValueKind == after.ValueKind && after.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in after.EnumerateObject())
            {
                var key = path.Length == 0 ? property.Name : path + "." + property.Name;
                if (!before.TryGetProperty(property.Name, out var old))
                {
                    return "Added " + key;
                }
                if (!JsonElement.DeepEquals(old, property.Value))
                {
                    return DescribeChange(old, property.Value, key);
                }
            }
            foreach (var property in before.EnumerateObject())
            {
                if (!after.TryGetProperty(property.Name, out _))
                {
                    return "Removed " + (path.Length == 0 ? property.Name : path + "." + property.Name);
                }
            }
        }
        if (before.ValueKind == after.ValueKind && after.ValueKind == JsonValueKind.Array)
        {
            if (path.EndsWith(".Inputs", StringComparison.Ordinal) || path is "SharedInputs" or "Entries")
            {
                var old = before.EnumerateArray().Select(item => item.ToString()).ToHashSet(StringComparer.Ordinal);
                var current = after.EnumerateArray().Select(item => item.ToString()).ToHashSet(StringComparer.Ordinal);
                var changes = current.Except(old).Select(file => "Added " + file)
                    .Concat(old.Except(current).Select(file => "Removed " + file)).Take(10).ToArray();
                if (changes.Length != 0)
                {
                    return path + " (" + string.Join(", ", changes) + ")";
                }
            }
            for (int i = 0; i < Math.Min(before.GetArrayLength(), after.GetArrayLength()); i++)
            {
                if (!JsonElement.DeepEquals(before[i], after[i]))
                {
                    return DescribeChange(before[i], after[i], $"{path}[{i}]");
                }
            }
        }
        return path.Length == 0 ? "Generated content differs" : "Changed " + path;
    }

    internal static void Publish(string outputRoot, bool check, string contract, string text)
    {
        using var document = JsonDocument.Parse(contract);
        if (document.RootElement.GetProperty("GeneratedBy").GetString() != "ProjectSync" ||
            !text.StartsWith(GraphStarlarkEmitter.Header, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Invalid prepared sync outputs");
        }
        // Validate both destinations before replacing either generated file.
        Verify(GraphStarlarkEmitter.ContractName, contract, "{\n  \"GeneratedBy\": \"ProjectSync\",");
        Verify(GraphStarlarkEmitter.BuildName, text, GraphStarlarkEmitter.Header);
        if (!check)
        {
            File.WriteAllText(Path.Combine(outputRoot, GraphStarlarkEmitter.ContractName), contract);
            File.WriteAllText(Path.Combine(outputRoot, GraphStarlarkEmitter.BuildName), text);
        }

        void Verify(string name, string expected, string header)
        {
            var path = Path.Combine(outputRoot, name);
            if (Directory.Exists(path) || new FileInfo(path).LinkTarget is not null)
            {
                throw new InvalidDataException("Refusing to replace a linked or directory " + name);
            }
            if (check)
            {
                var current = File.Exists(path) ? File.ReadAllText(path) : null;
                if (current == expected)
                {
                    return;
                }
                var reason = current == null ? "Missing file" : "Generated declaration differs";
                if (name == GraphStarlarkEmitter.ContractName && current != null)
                {
                    try
                    {
                        using var previous = JsonDocument.Parse(current);
                        reason = DescribeChange(previous.RootElement, document.RootElement);
                    }
                    catch (JsonException)
                    {
                        reason = "Invalid JSON";
                    }
                }
                throw new InvalidDataException($"{name} is stale. {reason}. Run your sync target (bazel run //:sync), then commit the generated files.");
            }
            if (File.Exists(path) && !File.ReadAllText(path).ReplaceLineEndings("\n").StartsWith(header, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Refusing to overwrite an authored " + name);
            }
        }
    }
}
