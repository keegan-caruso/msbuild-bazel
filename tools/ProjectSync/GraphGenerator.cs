using System.Text.Json;
using Microsoft.Build.Evaluation;

namespace RulesMSBuild.ProjectSync;

// Package build logic is evaluated only through an explicit offline-restore opt-in.
// Authored targets require reviewed document contracts and declared task inputs.
internal static class GraphGenerator
{
    internal static void ValidateToolProperty(string name, Dictionary<string, string> properties)
    {
        System.Xml.XmlConvert.VerifyNCName(name);
        if (MSBuildPolicy.IsReservedGraphProperty(name) || properties.ContainsKey(name))
        {
            throw new InvalidDataException("Reserved or conflicting graph tool property: " + name);
        }
    }

    internal static void Run(SyncOptions options, Action<EvaluatedGraph>? onEvaluated = null) =>
        Evaluate(options, (evaluated, qualified, contract, resolved) =>
        {
            onEvaluated?.Invoke(evaluated);
            PublishGraph(evaluated, qualified, contract, resolved);
        });

    internal static void Evaluate(SyncOptions options, Action<EvaluatedGraph, AnalyzedGraph, GraphContract, SyncOptions> consume,
        Action<EvaluatedGraph, AnalyzedGraph, GraphContract>? verifyBeforeQualification = null)
    {
        if (options.ResolveReferences && !options.PackageBuild)
        {
            throw new InvalidDataException("Resolving compiler references requires --package-build for private offline Restore and qualification Build");
        }
        var mappings = options.ResolvedMappings;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Root));
        var sdk = Path.TrimEndingDirectorySeparator(options.Sdk);
        var sdkRoot = Path.GetDirectoryName(Path.GetDirectoryName(sdk))!;
        var properties = new Dictionary<string, string>(mappings.Properties, StringComparer.OrdinalIgnoreCase) { ["Configuration"] = options.Configuration };
        if (options.Framework.Length != 0)
        {
            properties["TargetFramework"] = options.Framework;
        }
        GraphEntryProperties.Validate(options.Entries, mappings.EntryProperties, (options.View?.GraphToolProperties ?? []).Keys);
        if (options.GroupPlan is not null && mappings.EntryProperties.Count != 0)
        {
            throw new InvalidDataException("Project groups require shared global properties across groups");
        }
        if (!options.PackageBuild && mappings.CppCliHelpers.Count != 0)
        {
            throw new InvalidDataException("C++/CLI helper mappings require --package-build for locked offline Restore");
        }
        var solution = GraphSolutions.Validate(root, options.Entries, properties.Keys.Concat(mappings.EntryProperties.Values.SelectMany(values => values.Keys)).Concat((options.View?.GraphToolProperties ?? []).Keys));
        using var restored = options.PackageBuild ? new GraphEvaluationWorkspace(root, sdk, options.Entries, properties,
            options.View ?? throw new InvalidDataException("Package build sync requires declared package inputs"), options.View?.GraphToolProperties, mappings, options.SingleNode) : null;
        if (restored is not null)
        {
            root = restored.Root;
        }
        var resolved = options with
        {
            Root = root,
            Sdk = sdk,
            Mappings = mappings
        };

        using var collection = new ProjectCollection();
        var evaluated = GraphEvaluation.Evaluate(collection, resolved, sdkRoot, solution, properties, restored);
        options.GroupPlan?.ValidateGraph(evaluated, resolved);
        if (verifyBeforeQualification is not null)
        {
            var unqualified = resolved with
            {
                ResolveReferences = false
            };
            var analysis = GraphBoundaryAnalysis.Analyze(evaluated, collection, unqualified);
            verifyBeforeQualification(evaluated, analysis, BuildContract(evaluated, analysis, unqualified));
        }
        var qualified = GraphBoundaryAnalysis.Analyze(evaluated, collection, resolved);
        var contract = BuildContract(evaluated, qualified, resolved);
        consume(evaluated, qualified, contract, resolved);
    }

    private static void PublishGraph(EvaluatedGraph evaluated, AnalyzedGraph qualified, GraphContract initialContract, SyncOptions resolved)
    {
        var emission = GraphStarlarkEmitter.Emit(evaluated, qualified, initialContract, resolved);
        var contract = JsonSerializer.Serialize(emission.Contract, IndentedJson) + "\n";
        Publish(resolved.PublicationRoot ?? resolved.OutputRoot, resolved.Check, contract, emission.Text);
        if (resolved.PartitionReport)
        {
            PartitionGraph.Report(emission.PartitionGraph, emission.Plan);
        }
    }

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true, NewLine = "\n" };

    private static GraphContract BuildContract(
        EvaluatedGraph evaluated,
        AnalyzedGraph qualified,
        SyncOptions options)
    {
        var view = options.View;
        var mappings = options.ResolvedMappings;
        Dictionary<string, CppCliHelperContract>? cppCliHelpers = null;
        if (mappings.CppCliHelpers.Count != 0)
        {
            if (qualified.Restore is not null || mappings.Partitioning is not null)
            {
                throw new InvalidDataException("C++/CLI helper graphs require a whole graph action without prepared or partitioned Restore");
            }
            cppCliHelpers = mappings.CppCliHelpers.ToDictionary(
                pair => pair.Key,
                pair => new CppCliHelperContract(
                    pair.Value.Project,
                    pair.Value.Sha256,
                    pair.Value.TargetFramework,
                    pair.Value.RuntimeIdentifier,
                    evaluated.Restored!.HelperAssetsDirectories[pair.Key],
                    evaluated.Restored.HelperReferenceCaches[pair.Key]),
                StringComparer.Ordinal);
        }

        return new GraphContract(
            Version: ComputeContractVersion(evaluated, qualified, view, mappings),
            Entry: evaluated.Entry,
            SdkVersion: Path.GetFileName(evaluated.Sdk),
            Properties: evaluated.Properties,
            SharedInputs: qualified.Shared,
            Projects: qualified.Declarations,
            DefinitionDigests: evaluated.Definitions.Keys.Order(StringComparer.Ordinal).ToDictionary(
                path => path,
                path => qualified.PostBuildContentDigests?.GetValueOrDefault(path) ?? FileDigests.Sha256Lower(Path.Combine(evaluated.Root, path))),
            Entries: evaluated.Entries,
            PackageDigests: view?.GraphPackageDigests() ?? [],
            ToolProperties: view?.GraphToolProperties ?? [],
            Restore: qualified.Restore,
            InputDirectories: qualified.InputDirectories.Length == 0 ? null : qualified.InputDirectories,
            TemporaryDirectories: qualified.TemporaryDirectories.Length == 0 ? null : qualified.TemporaryDirectories,
            EntryProperties: mappings.EntryProperties.Count == 0 ? null : mappings.EntryProperties,
            InputTrees: view?.InputTrees is { Count: > 0 } trees ? trees : null,
            CppCliHelpers: cppCliHelpers,
            GeneratedBy: "ProjectSync",
            GroupRestoreEligible: qualified.GroupRestoreEligible)
        {
            RestorePlan = qualified.RestorePlan,
            RestoreLockedMode = qualified.RestoreLockedMode,
            ExecutionEngine = view?.GraphToolProperties.Keys.Contains("DesktopGraphHost", StringComparer.OrdinalIgnoreCase) == true
                ? GraphEngine.DesktopGraphHost : GraphEngine.InProcess,
            NativeAot = evaluated.Graph.ProjectNodes.Any(node =>
                node.ProjectInstance.GetPropertyValue("PublishAot").Equals("true", StringComparison.OrdinalIgnoreCase))
        };
    }

    private static int ComputeContractVersion(
        EvaluatedGraph evaluated,
        AnalyzedGraph qualified,
        WorkspaceView? view,
        GraphMappings mappings)
    {
        var bindings = qualified.Bindings;
        if (view?.HasBuildInputs == true)
        {
            return 13;
        }
        if (view?.InputTrees.Count > 0)
        {
            return 12;
        }
        if (qualified.DynamicPatterns.Length != 0)
        {
            return 11;
        }
        if (qualified.Resolved?.Count > 0 || bindings.Any(binding => binding.CompilerReferencesComplete))
        {
            return 10;
        }
        if (bindings.Any(binding => binding.CompilerReferences.Count != 0))
        {
            return 8;
        }
        if (bindings.Any(binding => binding.CompilerReference is not null))
        {
            return 7;
        }
        if (mappings.EntryProperties.Count != 0)
        {
            return 6;
        }
        if (qualified.TemporaryDirectories.Length != 0)
        {
            return 5;
        }
        if (qualified.InputDirectories.Length != 0)
        {
            return 4;
        }
        if (bindings.Any(binding => binding.ReferenceBoundary == true) ||
            evaluated.Graph.ProjectNodes.Any(node => qualified.ImplementationDependencies[node].Length != 0))
        {
            return 3;
        }
        return 2;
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

    internal static void Publish(string outputRoot, bool check, string contract, string? text)
    {
        using var document = JsonDocument.Parse(contract);
        if (document.RootElement.GetProperty("GeneratedBy").GetString() != "ProjectSync" ||
            (text is not null && !text.StartsWith(GraphStarlarkEmitter.Header, StringComparison.Ordinal)))
        {
            throw new InvalidDataException("Invalid prepared sync outputs");
        }
        // Validate all requested destinations before replacing any generated file.
        Verify(GraphStarlarkEmitter.ContractName, contract, "{\n  \"GeneratedBy\": \"ProjectSync\",");
        if (text is not null)
        {
            Verify(GraphStarlarkEmitter.BuildName, text, GraphStarlarkEmitter.Header);
        }
        if (!check)
        {
            File.WriteAllText(Path.Combine(outputRoot, GraphStarlarkEmitter.ContractName), contract);
            if (text is not null)
            {
                File.WriteAllText(Path.Combine(outputRoot, GraphStarlarkEmitter.BuildName), text);
            }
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
