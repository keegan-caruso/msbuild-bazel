using Microsoft.Build.Evaluation;
using Microsoft.Build.Graph;

namespace RulesMSBuild.ProjectSync;

internal sealed class AnalyzedGraph(
    string[] shared,
    RestoreContract? restore,
    Dictionary<ProjectGraphNode, string[]> compileGlobs,
    string[] dynamicPatterns,
    Dictionary<ProjectGraphNode, string[]> implementationDependencies,
    Dictionary<ProjectGraphNode, bool> boundaries,
    bool cachedPackages,
    bool partitionPackages,
    Dictionary<ProjectGraphNode, ResolvedGraphInputs>? resolved,
    Dictionary<string, ProjectContract> declarations,
    List<KeyValuePair<string, string>> dependencyCopies,
    bool sandboxLayout,
    string[] inputDirectories,
    string[] temporaryDirectories)
{
    internal string[] Shared => shared;
    internal RestoreContract? Restore => restore;
    internal Dictionary<ProjectGraphNode, string[]> CompileGlobs => compileGlobs;
    internal string[] DynamicPatterns => dynamicPatterns;
    internal Dictionary<ProjectGraphNode, string[]> ImplementationDependencies => implementationDependencies;
    internal bool CachedPackages => cachedPackages;
    internal bool PartitionPackages => partitionPackages;
    internal Dictionary<ProjectGraphNode, ResolvedGraphInputs>? Resolved => resolved;
    internal Dictionary<string, ProjectContract> Declarations => declarations;
    internal List<KeyValuePair<string, string>> DependencyCopies => dependencyCopies;
    internal bool SandboxLayout => sandboxLayout;
    internal string[] InputDirectories => inputDirectories;
    internal string[] TemporaryDirectories => temporaryDirectories;

    internal bool CanUseReferenceBoundary(ProjectGraphNode node) => boundaries[node];
}

internal static class GraphBoundaryAnalysis
{
    internal static AnalyzedGraph Analyze(
        EvaluatedGraph evaluated,
        ProjectCollection collection,
        SyncOptions options)
    {
        var outputRoot = options.OutputRoot;
        var view = options.View;
        var packageInputs = options.PackageInputs;
        var mappings = options.ResolvedMappings;
        var resolveReferences = options.ResolveReferences;
        var singleNode = options.SingleNode;
        var declaredSources = options.DeclaredSources;
        var inferReferences = options.InferReferences;
        var graph = evaluated.Graph;
        var root = evaluated.Root;
        var nativeLocks = graph.ProjectNodes.Select(node => NuGetLocks.ForProject(node.ProjectInstance.FullPath))
            .Where(File.Exists).Select(evaluated.Relative).Distinct();
        foreach (var nativeLock in nativeLocks)
        {
            evaluated.Definitions.TryAdd(nativeLock, 0);
        }
        var shared = (File.Exists(Path.Combine(root, "global.json")) ? new[] { "global.json" } : [])
            .Concat(packageInputs ?? [])
            .Concat(view?.InputTrees.Values.SelectMany(tree => tree.Files) ?? [])
            .Concat(view?.BuildInputs ?? [])
            .Concat(evaluated.EvaluationProducers.Keys)
            .Concat(nativeLocks)
            .Concat(evaluated.Solution ? evaluated.Entries : [])
            .Distinct().Order(StringComparer.Ordinal).ToArray();
        foreach (var path in shared)
        {
            if (!File.Exists(Path.Combine(root, WorkspaceView.Safe(path))))
            {
                throw new InvalidDataException("Missing declared package task input: " + path);
            }
        }
        if ((packageInputs ?? []).Intersect(view?.BuildInputs ?? [], StringComparer.Ordinal).Any())
        {
            throw new InvalidDataException("Build-only producer content cannot be a package task input");
        }

        var restore = GraphRestoreGenerator.Create(
            graph, mappings, evaluated.Definitions.Keys, shared, evaluated.Relative,
            view?.BuildInputs ?? [], view?.HasBuildInputs == true, evaluated.PackageBuild && view is not null,
            evaluated.Inputs.Values.SelectMany(files => files), evaluated.CustomRestoreDocuments.IsEmpty);
        if (restore is not null)
        {
            // Inferred Restore conservatively keys source bytes for its action.
            // Keep those bytes in their existing per-project Build keys rather
            // than promoting every source edit to a whole-graph invalidation.
            var projectInputs = restore.Inferred ? evaluated.Inputs.Values.SelectMany(files => files) : [];
            shared = shared.Concat(restore.Inputs.Except(evaluated.Definitions.Keys).Except(projectInputs, StringComparer.Ordinal))
                .Distinct().Order(StringComparer.Ordinal).ToArray();
            foreach (var path in restore.Inputs)
            {
                if (!File.Exists(Path.Combine(root, path)))
                {
                    throw new InvalidDataException("Missing declared Restore input: " + path);
                }
            }
        }

        var globOutputDirectories = !graph.ProjectNodes.Any(node => mappings.ForProject(evaluated.Relative(node.ProjectInstance.FullPath),
            node.ProjectInstance.GetPropertyValue("TargetFramework")).CompileGlobs.Length != 0) ? [] : graph.ProjectNodes.Where(node => GraphProjectKind.HasAssembly(node.ProjectInstance))
            .SelectMany(node => new[] { "OutputPath", "IntermediateOutputPath" }.Select(property =>
                evaluated.Relative(Path.TrimEndingDirectorySeparator(Path.GetFullPath(node.ProjectInstance.GetPropertyValue(property).Replace('\\', '/'), Path.GetDirectoryName(node.ProjectInstance.FullPath)!)))))
            .Concat(graph.ProjectNodes.SelectMany(node => mappings.ForProject(evaluated.Relative(node.ProjectInstance.FullPath), node.ProjectInstance.GetPropertyValue("TargetFramework")).TemporaryDirectories
                .Select(path => evaluated.Relative(Path.GetFullPath(node.ProjectInstance.ExpandString(path).Replace('\\', '/'), Path.GetDirectoryName(node.ProjectInstance.FullPath)!))))).ToArray();
        var compileGlobs = graph.ProjectNodes.ToDictionary(node => node, node => CompileGlobs.Qualify(outputRoot, root, node.ProjectInstance,
            mappings.ForProject(evaluated.Relative(node.ProjectInstance.FullPath), node.ProjectInstance.GetPropertyValue("TargetFramework")),
            evaluated.FixedInputs[ConfiguredProjectKey.Create(node.ProjectInstance)],
            shared.Concat(evaluated.Definitions.Keys).Concat(restore?.Inputs ?? []).Concat(restore?.Outputs ?? []),
            evaluated.Outputs.Values.SelectMany(paths => paths), globOutputDirectories, (view?.Labels ?? []).Keys, declaredSources));
        var dynamicPatterns = compileGlobs.Values.SelectMany(patterns => patterns).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

        var implementationReferenceNodes = new Lazy<HashSet<ProjectGraphNode>>(() => GraphProjectKind.ImplementationReferenceNodes(graph));
        var boundaries = new Dictionary<ProjectGraphNode, bool>();
        // Qualification executes SDK targets that can mutate ProjectReference items.
        // Export implementation roles from the original static graph.
        var implementationDependencies = graph.ProjectNodes.ToDictionary(node => node, node => ImplementationDependencies(evaluated, mappings, node));
        var qualificationNodes = resolveReferences ? graph.ProjectNodes.Where(node =>
            node.ProjectInstance.GetPropertyValue("Language") == "C#" &&
            CanUseReferenceBoundary(evaluated, mappings, implementationReferenceNodes, boundaries, node)).ToArray() : [];

        var cachedPackages = evaluated.PackageBuild && evaluated.StandardSdkRestore && view?.DefaultPackageLock is not null &&
            evaluated.PackageIdentities.Count > 0 && !evaluated.Solution && restore is null && mappings.EntryProperties.Count == 0 &&
            evaluated.CustomRestoreDocuments.IsEmpty && dynamicPatterns.Length == 0 &&
            view.GraphBindingLabels.Count == 0 && view.Labels.Count == 0 &&
            graph.ProjectNodes.Select(node => node.ProjectInstance.FullPath).Distinct(StringComparer.Ordinal).Count() == graph.ProjectNodes.Count &&
            graph.ProjectNodes.All(node =>
                node.ProjectInstance.FullPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) &&
                node.ProjectInstance.GetPropertyValue("ProjectAssetsFile") ==
                    Path.Combine(Path.GetDirectoryName(node.ProjectInstance.FullPath)!, "obj", "project.assets.json") &&
                node.ProjectInstance.GetPropertyValue("MSBuildProjectExtensionsPath").TrimEnd('/', '\\') ==
                    Path.Combine(Path.GetDirectoryName(node.ProjectInstance.FullPath)!, "obj"));
        var partitionPackages = cachedPackages && evaluated.PlainReferences && qualificationNodes.Length == graph.ProjectNodes.Count && graph.ProjectNodes.Count > 1 &&
            graph.ProjectNodes.All(node => implementationDependencies[node].Length == 0 &&
                node.ProjectInstance.GetPropertyValue("DocumentationFile").Length == 0) &&
            graph.ProjectNodes.Select(node => node.ProjectInstance.GetPropertyValue("TargetFramework")).Distinct().Count() == 1;

        ValidateInferenceEligibility(evaluated, mappings, partitionPackages, declaredSources, shared, inferReferences);

        var qualification = qualificationNodes.Length != 0 ? ResolvedGraphInputs.Build(
            graph, collection, root, evaluated.SdkRoot, qualificationNodes,
            node => CompilerProducts(evaluated, node), evaluated.Dependencies,
            evaluated.Inputs.Values.SelectMany(paths => paths).Concat(shared), evaluated.PackageIdentities,
            node => evaluated.Inputs[ConfiguredProjectKey.Create(node.ProjectInstance)].Concat(shared), singleNode, inferReferences) : null;
        var resolved = qualification?.Selections;
        var copySources = partitionPackages ? qualification!.CopySources() : null;
        var packaging = new PackagingOutputs(graph, evaluated.Relative);

        var declarations = new Dictionary<string, ProjectContract>(StringComparer.Ordinal);
        var sandboxFolders = new HashSet<string>(StringComparer.Ordinal);
        var sandboxLayout = true;
        var dependencyCopies = new List<KeyValuePair<string, string>>();
        foreach (var group in graph.ProjectNodes.GroupBy(node => evaluated.Relative(node.ProjectInstance.FullPath))
            .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            // Including the union makes an absent global property explicit. This
            // prevents an outer-node selector from also matching an inner node.
            var selectorKeys = group.SelectMany(node => node.ProjectInstance.GlobalProperties.Keys)
                .Where(key => (!evaluated.EvaluationProperties.ContainsKey(key) || evaluated.Properties.ContainsKey(key)) && (!evaluated.Solution || !GraphSolutions.DerivedProperty(key)))
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
            var configurations = group.OrderBy(node => ConfiguredProjectKey.Create(node.ProjectInstance), StringComparer.Ordinal).Select(node =>
            {
                var useBoundary = CanUseReferenceBoundary(evaluated, mappings, implementationReferenceNodes, boundaries, node);
                var outputs = evaluated.Outputs[ConfiguredProjectKey.Create(node.ProjectInstance)];
                var packFiles = packaging.PackFiles(node, outputs);
                var globs = compileGlobs[node];
                var outputDirectories = !GraphProjectKind.HasAssembly(node.ProjectInstance) ? [] :
                    new[] { "OutputPath", "IntermediateOutputPath" }.Select(property =>
                    {
                        var value = node.ProjectInstance.GetPropertyValue(property);
                        if (value.Length == 0)
                        {
                            throw new InvalidDataException("Missing graph output property: " + property);
                        }
                        return evaluated.Relative(Path.TrimEndingDirectorySeparator(Path.GetFullPath(value.Replace('\\', '/'), Path.GetDirectoryName(node.ProjectInstance.FullPath)!)));
                    }).Distinct().ToArray();
                return new ProjectConfiguration(
                    Properties: selectorKeys.ToDictionary(key => key, key => node.ProjectInstance.GlobalProperties.TryGetValue(key, out var value) ? value : ""),
                    Inputs: evaluated.Inputs[ConfiguredProjectKey.Create(node.ProjectInstance)].Where(path => !globs.Any(pattern => GraphSourcePattern.Matches(pattern, path))).ToArray(),
                    OutputDirectories: outputDirectories,
                    ReferenceBoundary: useBoundary,
                    DependencyCopies: useBoundary ? DependencyCopies(evaluated, mappings, resolved, copySources, node) : new Dictionary<string, string>(),
                    OutputFiles: outputs,
                    ImplementationDependencies: implementationDependencies[node],
                    CompilerReference: CompilerReference(evaluated, mappings, node),
                    CompilerReferences: CompilerReferences(evaluated, mappings, implementationReferenceNodes, boundaries, resolved, node),
                    CompilerReferencesComplete: resolved?.ContainsKey(node) == true || mappings.ForProject(group.Key, node.ProjectInstance.GetPropertyValue("TargetFramework")).CompilerReferencesComplete,
                    CompileGlobs: globs.Length == 0 ? null : globs,
                    PackOutputFiles: packFiles.Length == 0 ? null : packFiles,
                    PublishDirectory: packaging.PublishDirectory(node));
            }).ToArray();
            sandboxLayout = sandboxLayout && configurations.Length == 1 &&
                GraphProjectKind.HasSandboxLayout(group.Key, configurations[0].OutputDirectories, sandboxFolders);
            foreach (var configured in configurations)
            {
                dependencyCopies.AddRange(configured.DependencyCopies!);
            }
            declarations.Add(group.Key, new ProjectContract([], [], Configurations: configurations));
        }

        var inputDirectories = graph.ProjectNodes.SelectMany(node => mappings.ForProject(evaluated.Relative(node.ProjectInstance.FullPath),
            node.ProjectInstance.GetPropertyValue("TargetFramework")).InputDirectories)
            .Concat(view?.InputTrees.Keys.AsEnumerable() ?? [])
            .Select(WorkspaceView.Safe).Distinct().Order(StringComparer.Ordinal).ToArray();
        foreach (var directory in inputDirectories)
        {
            if (!Directory.Exists(Path.Combine(root, directory)))
            {
                throw new InvalidDataException("Declared input directory must exist during sync: " + directory);
            }
        }
        var temporaryDirectories = graph.ProjectNodes.Where(node => GraphProjectKind.HasAssembly(node.ProjectInstance) || GraphProjectKind.IsNoTargets(node.ProjectInstance))
            .SelectMany(node => mappings.ForProject(evaluated.Relative(node.ProjectInstance.FullPath), node.ProjectInstance.GetPropertyValue("TargetFramework")).TemporaryDirectories
                .Select(path => evaluated.Relative(Path.GetFullPath(node.ProjectInstance.ExpandString(path).Replace('\\', '/'), Path.GetDirectoryName(node.ProjectInstance.FullPath)!))))
            .Distinct().Order(StringComparer.Ordinal).ToArray();

        return new AnalyzedGraph(
            shared, restore, compileGlobs, dynamicPatterns, implementationDependencies, boundaries,
            cachedPackages, partitionPackages, resolved, declarations, dependencyCopies, sandboxLayout,
            inputDirectories, temporaryDirectories);
    }

    private static void ValidateInferenceEligibility(
        EvaluatedGraph evaluated,
        GraphMappings mappings,
        bool partitionPackages,
        IReadOnlySet<string>? declaredSources,
        string[] shared,
        bool inferReferences)
    {
        if (!inferReferences)
        {
            return;
        }
        var graph = evaluated.Graph;
        if (!partitionPackages || declaredSources is null ||
            mappings.Properties.Keys.Any(key => key is not ("DisableTransitiveProjectReferences" or "EnableSourceControlManagerQueries") &&
                !(evaluated.LockedStaticRestore && key == "RestoreUseStaticGraphEvaluation")) ||
            graph.ProjectNodes.Any(node => node.ProjectInstance.GetPropertyValue("DisableTransitiveProjectReferences") != "true" ||
                node.ProjectInstance.GetPropertyValue("TargetRefPath").Length == 0 ||
                node.ProjectInstance.GetPropertyValue("CopyLocalLockFileAssemblies") == "true" && !graph.EntryPointNodes.Contains(node)))
        {
            throw new InvalidDataException("Reference inference requires a declared, locked single-framework library graph with direct references");
        }
        if (declaredSources.Any(path => path.EndsWith(".cs", StringComparison.Ordinal) &&
            (!evaluated.CompilerSources.ContainsKey(path) || evaluated.Definitions.ContainsKey(path) || shared.Contains(path))))
        {
            throw new InvalidDataException("Reference inference requires declared C# files to be Compile inputs outside shared inputs and definitions");
        }
        if (LibraryAssets.Select(graph.ProjectNodes.Select(node => evaluated.Relative(node.ProjectInstance.FullPath)), evaluated.Root,
            Directory.EnumerateFiles(Path.Combine(evaluated.Root, ".nuget"), "*", SearchOption.AllDirectories).Select(evaluated.Relative)) is null)
        {
            throw new InvalidDataException("Reference inference requires plain managed NuGet libraries");
        }
    }

    private static string[] ImplementationDependencies(EvaluatedGraph evaluated, GraphMappings mappings, ProjectGraphNode node)
    {
        var binding = mappings.ForProject(evaluated.Relative(node.ProjectInstance.FullPath), node.ProjectInstance.GetPropertyValue("TargetFramework"));
        foreach (var path in binding.ImplementationDependencies)
        {
            WorkspaceView.Safe(path);
            if (!node.ProjectReferences.Any(dependency => evaluated.Relative(dependency.ProjectInstance.FullPath) == path))
            {
                throw new InvalidDataException("Implementation dependency must be a direct ProjectReference: " + path);
            }
        }
        var analyzers = node.ProjectInstance.GetItems("ProjectReference")
            .Where(item => item.GetMetadataValue("OutputItemType").Equals("Analyzer", StringComparison.OrdinalIgnoreCase))
            .Select(item => evaluated.Relative(Path.GetFullPath(item.EvaluatedInclude.Replace('\\', '/'), Path.GetDirectoryName(node.ProjectInstance.FullPath)!)))
            // Outer SDK dispatchers evaluate these items but schedule only
            // their inner builds. Each inner node owns its analyzer edges.
            .Where(path => node.ProjectReferences.Any(dependency => evaluated.Relative(dependency.ProjectInstance.FullPath) == path));
        return binding.ImplementationDependencies.Concat(analyzers).Distinct().Order(StringComparer.Ordinal).ToArray();
    }

    private static IEnumerable<string> CompilerProducts(EvaluatedGraph evaluated, ProjectGraphNode current)
    {
        var directory = Path.GetDirectoryName(current.ProjectInstance.FullPath)!;
        var owned = new[] { "OutputPath", "IntermediateOutputPath" }.Select(current.ProjectInstance.GetPropertyValue).Where(value => value.Length != 0)
            .Select(value => Path.TrimEndingDirectorySeparator(Path.GetFullPath(value.Replace('\\', '/'), directory)) + Path.DirectorySeparatorChar).ToArray();
        return new[] { "TargetPath", "TargetRefPath" }.Select(current.ProjectInstance.GetPropertyValue).Where(value => value.Length != 0)
            .Select(value => Path.GetFullPath(value.Replace('\\', '/'), directory)).Where(value => owned.Any(prefix => value.StartsWith(prefix, StringComparison.Ordinal)))
            .Concat(evaluated.Outputs[ConfiguredProjectKey.Create(current.ProjectInstance)].Select(value => Path.GetFullPath(value, evaluated.Root)));
    }

    private static string? CompilerReference(EvaluatedGraph evaluated, GraphMappings mappings, ProjectGraphNode node)
    {
        var expression = mappings.ForProject(evaluated.Relative(node.ProjectInstance.FullPath), node.ProjectInstance.GetPropertyValue("TargetFramework")).CompilerReference;
        if (expression is null)
        {
            return null;
        }
        var relative = WorkspaceView.Safe(node.ProjectInstance.ExpandString(expression).Replace('\\', '/'));
        var path = Path.GetFullPath(relative, evaluated.Root);
        RulesMSBuild.GraphCompilerReferences.Validate(node, path, current => CompilerProducts(evaluated, current));
        return relative;
    }

    private static Dictionary<string, string> CompilerReferences(
        EvaluatedGraph evaluated,
        GraphMappings mappings,
        Lazy<HashSet<ProjectGraphNode>> implementationReferenceNodes,
        Dictionary<ProjectGraphNode, bool> boundaries,
        Dictionary<ProjectGraphNode, ResolvedGraphInputs>? resolved,
        ProjectGraphNode node)
    {
        var binding = mappings.ForProject(evaluated.Relative(node.ProjectInstance.FullPath), node.ProjectInstance.GetPropertyValue("TargetFramework"));
        if (binding.CompilerReferencesComplete && binding.ReferenceBoundary != true ||
            (binding.CompilerReferences.Count != 0 || binding.CompilerReferencesComplete) && !CanUseReferenceBoundary(evaluated, mappings, implementationReferenceNodes, boundaries, node))
        {
            throw new InvalidDataException("Consumer compiler references require a reviewed reference boundary: " + evaluated.Relative(node.ProjectInstance.FullPath));
        }
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (producer, expression) in binding.CompilerReferences.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var project = WorkspaceView.Safe(producer);
            var relative = WorkspaceView.Safe(node.ProjectInstance.ExpandString(expression).Replace('\\', '/'));
            RulesMSBuild.GraphCompilerReferences.ValidateConsumer(node, Path.GetFullPath(project, evaluated.Root), Path.GetFullPath(relative, evaluated.Root), current => CompilerProducts(evaluated, current));
            result.Add(project, relative);
        }
        if (resolved?.TryGetValue(node, out var selection) == true)
        {
            if (result.Any(pair => !selection.CompilerReferences.TryGetValue(pair.Key, out var path) || path != pair.Value))
            {
                throw new InvalidDataException("Explicit compiler references differ from SDK selection: " + evaluated.Relative(node.ProjectInstance.FullPath));
            }
            return selection.CompilerReferences;
        }
        return result;
    }

    private static bool CanUseReferenceBoundary(
        EvaluatedGraph evaluated,
        GraphMappings mappings,
        Lazy<HashSet<ProjectGraphNode>> implementationReferenceNodes,
        Dictionary<ProjectGraphNode, bool> boundaries,
        ProjectGraphNode node)
    {
        if (boundaries.TryGetValue(node, out var boundary))
        {
            return boundary;
        }
        var binding = mappings.ForProject(evaluated.Relative(node.ProjectInstance.FullPath), node.ProjectInstance.GetPropertyValue("TargetFramework"));
        if (binding.DependencyCopies.Count != 0 && binding.ReferenceBoundary != true)
        {
            throw new InvalidDataException("Explicit dependency copies require a reviewed reference boundary: " + evaluated.Relative(node.ProjectInstance.FullPath));
        }
        // F# consumers can use inline bodies and optimization metadata from
        // implementation assemblies. Reference-assembly equality alone does
        // not establish a safe dependency boundary for this graph closure.
        if (implementationReferenceNodes.Value.Contains(node))
        {
            if (binding.ReferenceBoundary == true)
            {
                throw new InvalidDataException("F# and C++/CLI graphs require implementation dependency fingerprints: " + evaluated.Relative(node.ProjectInstance.FullPath));
            }
            return boundaries[node] = false;
        }
        if (binding.ReferenceBoundary is not null)
        {
            var supported = GraphProjectKind.HasAssembly(node.ProjectInstance) &&
                evaluated.Dependencies(node).Append(node).All(current =>
                    (!GraphProjectKind.HasAssembly(current.ProjectInstance) || HasStandardSymbols(current)) &&
                    new[] { "PublishTrimmed", "PublishReadyToRun", "PublishAot", "PublishSingleFile" }.All(property =>
                        !current.ProjectInstance.GetPropertyValue(property).Equals("true", StringComparison.OrdinalIgnoreCase)));
            if (binding.ReferenceBoundary == true && GraphProjectKind.HasAssembly(node.ProjectInstance) && !supported)
            {
                throw new InvalidDataException("Reviewed reference boundary requires standard managed outputs without publish transforms: " + evaluated.Relative(node.ProjectInstance.FullPath));
            }
            return boundaries[node] = binding.ReferenceBoundary == true && supported;
        }
        return boundaries[node] = GraphProjectKind.HasAssembly(node.ProjectInstance) &&
            evaluated.Dependencies(node).Append(node).All(current =>
                !current.ProjectInstance.GetPropertyValue("UsingMicrosoftNETSdkRazor").Equals("true", StringComparison.OrdinalIgnoreCase) &&
                mappings.ForProject(evaluated.Relative(current.ProjectInstance.FullPath), current.ProjectInstance.GetPropertyValue("TargetFramework")).Documents.Count == 0 &&
                mappings.ForProject(evaluated.Relative(current.ProjectInstance.FullPath), current.ProjectInstance.GetPropertyValue("TargetFramework")).InputItems.Count == 0 &&
                mappings.ForProject(evaluated.Relative(current.ProjectInstance.FullPath), current.ProjectInstance.GetPropertyValue("TargetFramework")).OutputFiles.Length == 0 &&
                new[] { "PublishTrimmed", "PublishReadyToRun", "PublishAot", "PublishSingleFile" }.All(property =>
                    !current.ProjectInstance.GetPropertyValue(property).Equals("true", StringComparison.OrdinalIgnoreCase)) &&
                current.ProjectInstance.GetItems("ProjectReference").All(item =>
                    item.GetMetadataValue("OutputItemType").Length == 0 &&
                    item.GetMetadataValue("Targets").Length == 0 &&
                    item.GetMetadataValue("ReferenceOutputAssembly") is "" or "true" &&
                    item.GetMetadataValue("Private") is "" or "true") &&
                (current == node || current.ProjectInstance.GetPropertyValue("OutputType").Equals("Library", StringComparison.OrdinalIgnoreCase)) &&
                current.ProjectInstance.GetItems("PackageReference").Count == 0 &&
                (!GraphProjectKind.HasAssembly(current.ProjectInstance) || HasStandardSymbols(current)) &&
                current.ProjectInstance.GetItems("EmbeddedResource").Count == 0 &&
                MSBuildPolicy.TrackedFileItemKinds.SelectMany(current.ProjectInstance.GetItems).All(item =>
                    item.GetMetadataValue("CopyToOutputDirectory") is "" or "Never" &&
                    item.GetMetadataValue("CopyToPublishDirectory") is "" or "Never"));
    }

    private static bool HasStandardSymbols(ProjectGraphNode node)
    {
        var project = node.ProjectInstance;
        var target = project.GetPropertyValue("TargetPath");
        if (Path.GetExtension(target) != ".dll" || project.GetPropertyValue("PdbFile").Length != 0)
        {
            return false;
        }
        var documentation = project.GetPropertyValue("DocumentationFile");
        if (documentation.Length == 0)
        {
            return true;
        }
        var directory = Path.GetDirectoryName(project.FullPath)!;
        var expected = Path.Combine(project.GetPropertyValue("IntermediateOutputPath"), Path.ChangeExtension(Path.GetFileName(target), ".xml"));
        var path = Path.GetFullPath(documentation, directory);
        return path == Path.GetFullPath(expected, directory) || path == Path.GetFullPath(Path.ChangeExtension(target, ".xml"), directory);
    }

    private static IEnumerable<ProjectGraphNode> RuntimeDependencies(ProjectGraphNode node)
    {
        var seen = new HashSet<(ProjectGraphNode, bool)>();
        var copies = new HashSet<ProjectGraphNode>();
        var pending = new Stack<(ProjectGraphNode Node, bool Copy)>();
        pending.Push((node, false));
        while (pending.TryPop(out var current))
        {
            foreach (var dependency in current.Node.ProjectReferences)
            {
                // Graph-injected edges can reach tool-only closures. Recover
                // roles through authored references and outer coordination.
                var authored = current.Node.ProjectInstance.GetItems("ProjectReference").Where(item =>
                    Path.GetFullPath(item.EvaluatedInclude.Replace('\\', '/'), Path.GetDirectoryName(current.Node.ProjectInstance.FullPath)!) == dependency.ProjectInstance.FullPath).ToArray();
                var references = authored.Where(item => !item.GetMetadataValue("ReferenceOutputAssembly").Equals("false", StringComparison.OrdinalIgnoreCase)).ToArray();
                var runtimeEdge = authored.Length != 0 ? references.Length != 0 : current.Node.ProjectInstance.FullPath == dependency.ProjectInstance.FullPath;
                var copy = authored.Length != 0
                    ? references.Any(item => !item.GetMetadataValue("Private").Equals("false", StringComparison.OrdinalIgnoreCase))
                    : current.Copy;
                if (!runtimeEdge || !seen.Add((dependency, copy)))
                {
                    continue;
                }
                if (copy && copies.Add(dependency))
                {
                    yield return dependency;
                }
                pending.Push((dependency, copy));
            }
        }
    }

    private static Dictionary<string, string> DependencyCopies(
        EvaluatedGraph evaluated,
        GraphMappings mappings,
        Dictionary<ProjectGraphNode, ResolvedGraphInputs>? resolved,
        Dictionary<string, string>? copySources,
        ProjectGraphNode node)
    {
        var copies = new Dictionary<string, string>(StringComparer.Ordinal);
        var project = node.ProjectInstance;
        var directory = Path.GetDirectoryName(project.FullPath)!;
        var output = Path.GetDirectoryName(Path.GetFullPath(project.GetPropertyValue("TargetPath"), directory))!;
        var publish = project.GetPropertyValue("PublishDir");
        var destinations = publish.Length == 0 ? new[] { output } : new[] { output, PackagingOutputs.OutputDirectory(project, "PublishDir") };
        var binding = mappings.ForProject(evaluated.Relative(project.FullPath), project.GetPropertyValue("TargetFramework"));
        foreach (var (destination, source) in binding.DependencyCopies)
        {
            var target = WorkspaceView.Safe(project.ExpandString(destination).Replace('\\', '/'));
            var producer = WorkspaceView.Safe(project.ExpandString(source).Replace('\\', '/'));
            var extension = Path.GetExtension(producer);
            var parts = producer.Split('/');
            var package = evaluated.PackageBuild && binding.PreparedRestore == true && parts.Length >= 5 && parts[0] == ".nuget" &&
                evaluated.PackageIdentities.Contains(parts[1] + "/" + parts[2]) && File.Exists(Path.Combine(evaluated.Root, Path.ChangeExtension(producer, ".dll")));
            var allowed = extension is ".dll" or ".pdb" or ".xml" &&
                (package || evaluated.Dependencies(node).Where(dependency => GraphProjectKind.HasAssembly(dependency.ProjectInstance)).Any(dependency =>
                {
                    var path = Path.GetFullPath(dependency.ProjectInstance.GetPropertyValue("TargetPath"), Path.GetDirectoryName(dependency.ProjectInstance.FullPath)!);
                    return producer == evaluated.Relative(Path.ChangeExtension(path, extension));
                }));
            if (!allowed || !destinations.Any(path => target == evaluated.Relative(Path.Combine(path, Path.GetFileName(producer)))) ||
                target == evaluated.Relative(Path.ChangeExtension(Path.GetFullPath(project.GetPropertyValue("TargetPath"), directory), extension)))
            {
                throw new InvalidDataException("Explicit dependency copy must bind a managed dependency product or prepared locked package to its consumer output: " + target + " <- " + producer);
            }
            copies.Add(target, producer);
        }
        var explicitTargets = copies.Keys.ToHashSet(StringComparer.Ordinal);
        if (resolved?.TryGetValue(node, out var selection) == true)
        {
            foreach (var (destination, source) in copies)
            {
                if (!selection.DependencyCopies.TryGetValue(destination, out var actual) || actual != source)
                {
                    throw new InvalidDataException("Explicit dependency copy differs from SDK selection: " + destination);
                }
            }
            if (copySources is not null)
            {
                foreach (var destination in selection.DependencyCopies.Keys)
                {
                    selection.DependencyCopies[destination] = copySources[destination];
                }
            }
            return selection.DependencyCopies;
        }
        foreach (var dependency in RuntimeDependencies(node).Where(current => GraphProjectKind.HasAssembly(current.ProjectInstance))
            .OrderBy(current => ConfiguredProjectKey.Create(current.ProjectInstance), StringComparer.Ordinal))
        {
            var source = Path.GetFullPath(dependency.ProjectInstance.GetPropertyValue("TargetPath"), Path.GetDirectoryName(dependency.ProjectInstance.FullPath)!);
            foreach (var extension in new[] { ".dll", ".pdb", ".xml" })
            {
                var producer = evaluated.Relative(Path.ChangeExtension(source, extension));
                foreach (var destination in destinations)
                {
                    var target = evaluated.Relative(Path.Combine(destination, Path.GetFileName(producer)));
                    if (explicitTargets.Contains(target))
                    {
                        continue;
                    }
                    if (copies.TryGetValue(target, out var existing) && existing != producer)
                    {
                        throw new InvalidDataException("Ambiguous graph dependency copy: " + target + " <- " + existing + " or " + producer);
                    }
                    copies[target] = producer;
                }
            }
        }
        return copies;
    }
}
