using Microsoft.Build.Evaluation;
using Microsoft.Build.Graph;

namespace RulesMSBuild.ProjectSync;

internal sealed record GraphLayout(
    string[] Shared, string[] InputDirectories, string[] TemporaryDirectories, ProjectBinding[] Bindings,
    bool SandboxLayout, Dictionary<ProjectGraphNode, string[]> CompileGlobs, string[] DynamicPatterns);

internal sealed record GraphBoundaries(
    Dictionary<ProjectGraphNode, string[]> ImplementationDependencies,
    Dictionary<ProjectGraphNode, bool> ReferenceBoundaries,
    Dictionary<string, ProjectContract> Declarations,
    List<KeyValuePair<string, string>> DependencyCopies);

internal sealed record AnalyzedGraph(
    GraphLayout Layout, GraphBoundaries Boundaries, RestoreContract? Restore,
    bool CachedPackages, bool PartitionPackages, QualifiedGraph? Qualification, bool? GroupRestoreEligible,
    RestoreAssets RestorePlan, string[] RestoreLockedMode)
{
    internal string[] Shared => Layout.Shared;
    internal Dictionary<ProjectGraphNode, string[]> CompileGlobs => Layout.CompileGlobs;
    internal string[] DynamicPatterns => Layout.DynamicPatterns;
    internal Dictionary<ProjectGraphNode, string[]> ImplementationDependencies => Boundaries.ImplementationDependencies;
    internal Dictionary<ProjectGraphNode, ResolvedGraphInputs>? Resolved => Qualification?.Selections;
    internal IReadOnlyDictionary<string, string>? PostBuildContentDigests => Qualification?.PostBuildContentDigests;
    internal Dictionary<string, ProjectContract> Declarations => Boundaries.Declarations;
    internal List<KeyValuePair<string, string>> DependencyCopies => Boundaries.DependencyCopies;
    internal bool SandboxLayout => Layout.SandboxLayout;
    internal string[] InputDirectories => Layout.InputDirectories;
    internal string[] TemporaryDirectories => Layout.TemporaryDirectories;
    internal ProjectBinding[] Bindings => Layout.Bindings;

    internal bool CanUseReferenceBoundary(ProjectGraphNode node) => Boundaries.ReferenceBoundaries[node];
}

internal static class GraphBoundaryAnalysis
{
    private sealed record NodeMetadata(
        string RelativePath,
        string TargetFramework,
        ProjectBinding Binding,
        string[] OutputDirectories,
        string[] TemporaryDirectories);

    private sealed record PartitionBoundarySelection(
        Lazy<HashSet<ProjectGraphNode>> ImplementationReferenceNodes,
        Dictionary<ProjectGraphNode, bool> Boundaries,
        Dictionary<ProjectGraphNode, string[]> ImplementationDependencies,
        ProjectGraphNode[] QualificationNodes,
        bool CachedPackages,
        bool PartitionPackages);

    internal static AnalyzedGraph Analyze(
        EvaluatedGraph evaluated,
        ProjectCollection collection,
        SyncOptions options)
    {
        var (shared, locked) = CollectSharedInputs(evaluated, options);
        var metadata = CollectNodeMetadata(evaluated, options.ResolvedMappings);
        bool packageFreeLockedScope = IsPackageFreeLockedScope(evaluated, options);
        var restore = CreateRestoreContract(evaluated, metadata, options, packageFreeLockedScope, ref shared);
        var (compileGlobs, dynamicPatterns) = ResolveCompileGlobs(evaluated, metadata, shared, restore, options);
        var selection = SelectPartitionBoundaries(evaluated, metadata, restore, dynamicPatterns, options, packageFreeLockedScope);
        bool? groupRestoreEligible = options.GroupPlan is null ? null :
            evaluated.GroupRestore && evaluated.StandardSdkRestore && restore is null && dynamicPatterns.Length == 0 &&
            options.View is { Labels.Count: 0, GraphBindingLabels.Count: 0 } &&
            (!options.PackageBuild && options.View.DefaultPackageLock is null || options.PackageBuild && options.View.DefaultPackageLock is not null) &&
            evaluated.Graph.ProjectNodes.All(HasProjectLocalAssets);

        // Decide before qualification can mutate obj or populate more packages.
        // An inventory shared across groups can include unused archives.
        var restorePlan = RestoreAssets.ProjectOnly;
        if (!packageFreeLockedScope && options.View?.GraphPackageArchives().Any() == true)
        {
            restorePlan = RestoreAssets.PackageStore;
            if ((selection.CachedPackages || groupRestoreEligible == true) &&
                LibraryAssets.Select(metadata.Values.Select(info => info.RelativePath), evaluated.Root,
                    LibraryAssets.PackageFiles(evaluated.Root), evaluated.AssetsCache) is not null)
            {
                restorePlan = RestoreAssets.ManagedLibraries;
            }
            else
            {
                if (groupRestoreEligible == true)
                {
                    groupRestoreEligible = false;
                }
                selection = selection with
                {
                    PartitionPackages = false
                };
            }
        }
        if (options.GroupPlan is null && options.View?.DefaultPackageLock is not null && !selection.CachedPackages)
        {
            groupRestoreEligible = false;
        }
        var qualificationMode = ChooseQualificationMode(evaluated, selection, options, shared, restorePlan);
        if (options.CompileMembership && InvalidCompileSource(evaluated, options.DeclaredSources!, shared) is { } invalid)
        {
            throw new InvalidDataException("Compile membership requires declared C# files to be Compile inputs outside shared inputs and definitions: " + invalid);
        }

        var qualification = selection.QualificationNodes.Length != 0 ? ResolvedGraphInputs.Build(
            evaluated, collection, selection.QualificationNodes, node => CompilerProducts(evaluated, node),
            shared, options.SingleNode, qualificationMode) : null;
        if (qualification is not null)
        {
            evaluated.ClearVerifiedDirectories();
        }
        var copySources = selection.PartitionPackages ? qualification!.CopySources() : null;
        var (declarations, sandboxLayout, dependencyCopies) = BuildProjectDeclarations(
            evaluated, metadata, compileGlobs, selection, qualification?.Selections, copySources,
            inferUnqualifiedCopies: !options.ClassifyReferences || options.ResolveReferences);
        var (inputDirectories, temporaryDirectories) = CollectWorkspaceDirectories(evaluated, metadata, options.View);

        return new AnalyzedGraph(
            new(shared, inputDirectories, temporaryDirectories, metadata.Values.Select(info => info.Binding).ToArray(),
                sandboxLayout, compileGlobs, dynamicPatterns),
            new(selection.ImplementationDependencies, selection.Boundaries, declarations, dependencyCopies),
            restore, selection.CachedPackages, selection.PartitionPackages, qualification, groupRestoreEligible, restorePlan, locked);
    }

    private static (string[] Shared, string[] Locked) CollectSharedInputs(EvaluatedGraph evaluated, SyncOptions options)
    {
        var root = evaluated.Root;
        var view = options.View;
        var packageInputs = options.PackageInputs;
        var locked = new SortedSet<string>(StringComparer.Ordinal);
        var nativeLocks = new HashSet<string>(StringComparer.Ordinal);
        foreach (var project in evaluated.Graph.ProjectNodes.Select(node => node.ProjectInstance.FullPath).Distinct(StringComparer.Ordinal))
        {
            var path = NuGetLocks.ForProject(project);
            if (File.Exists(path))
            {
                locked.Add(evaluated.Relative(project));
                var relative = evaluated.Relative(path);
                nativeLocks.Add(relative);
                evaluated.Definitions.TryAdd(relative, 0);
            }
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
        if (evaluated.Solution && shared.Any(NuGetLocks.IsLockFile))
        {
            locked.UnionWith(evaluated.Entries);
        }
        return (shared, locked.ToArray());
    }

    private static Dictionary<ProjectGraphNode, NodeMetadata> CollectNodeMetadata(
        EvaluatedGraph evaluated,
        GraphMappings mappings)
    {
        var metadata = new Dictionary<ProjectGraphNode, NodeMetadata>(evaluated.Graph.ProjectNodes.Count);
        foreach (var node in evaluated.Graph.ProjectNodes)
        {
            var project = node.ProjectInstance;
            var relativePath = evaluated.Relative(project.FullPath);
            var targetFramework = project.GetPropertyValue("TargetFramework");
            var binding = mappings.ForProject(relativePath, targetFramework);
            var projectDir = Path.GetDirectoryName(project.FullPath)!;
            string[] nodeOutputs = [];
            if (GraphProjectKind.HasAssembly(project))
            {
                nodeOutputs = new[] { "OutputPath", "IntermediateOutputPath" }.Select(property =>
                {
                    var value = project.GetPropertyValue(property);
                    if (value.Length == 0)
                    {
                        throw new InvalidDataException("Missing graph output property: " + property);
                    }
                    return evaluated.Relative(PackagingOutputs.OutputDirectory(project, property));
                }).Distinct().ToArray();
            }
            var nodeTemps = binding.TemporaryDirectories
                .Select(path => evaluated.Relative(Path.GetFullPath(project.ExpandString(path).Replace('\\', '/'), projectDir)))
                .ToArray();
            metadata.Add(node, new NodeMetadata(relativePath, targetFramework, binding, nodeOutputs, nodeTemps));
        }
        return metadata;
    }

    private static RestoreContract? CreateRestoreContract(
        EvaluatedGraph evaluated,
        Dictionary<ProjectGraphNode, NodeMetadata> metadata,
        SyncOptions options,
        bool packageFreeLockedScope,
        ref string[] shared)
    {
        var view = options.View;
        // Full qualification can run Restore even for an unlocked source-only
        // group. Keep its split Build on fresh Restore, just like membership
        // qualification. Explicit preparedRestore mappings still apply.
        var sourceGroup = options.GroupPlan is not null &&
            view is { DefaultPackageLock: null, Labels.Count: 0, GraphBindingLabels.Count: 0, HasBuildInputs: false };
        var restore = GraphRestoreGenerator.Create(
            evaluated.Graph,
            node => metadata[node].Binding,
            evaluated.IsStandardNetSdk,
            evaluated.Definitions.Keys,
            shared,
            evaluated.Relative,
            view?.BuildInputs ?? [],
            view?.HasBuildInputs == true,
            evaluated.PackageBuild && view is not null && !packageFreeLockedScope && !sourceGroup,
            evaluated.Inputs.Values.SelectMany(files => files),
            evaluated.CustomRestoreDocuments.IsEmpty);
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
                if (!File.Exists(Path.Combine(evaluated.Root, path)))
                {
                    throw new InvalidDataException("Missing declared Restore input: " + path);
                }
            }
        }
        return restore;
    }

    private static (Dictionary<ProjectGraphNode, string[]> CompileGlobs, string[] DynamicPatterns) ResolveCompileGlobs(
        EvaluatedGraph evaluated,
        Dictionary<ProjectGraphNode, NodeMetadata> metadata,
        string[] shared,
        RestoreContract? restore,
        SyncOptions options)
    {
        var graph = evaluated.Graph;
        var hasAnyCompileGlobs = metadata.Values.Any(info => info.Binding.CompileGlobs.Length != 0);
        var globOutputDirectories = !hasAnyCompileGlobs ? [] : graph.ProjectNodes
            .SelectMany(node => metadata[node].OutputDirectories.Concat(metadata[node].TemporaryDirectories))
            .ToArray();
        var reservedForGlobs = shared.Concat(evaluated.Definitions.Keys).Concat(restore?.Inputs ?? []).Concat(restore?.Outputs ?? []).ToArray();
        var allOutputFiles = evaluated.Outputs.Values.SelectMany(paths => paths).ToArray();
        var compileGlobs = graph.ProjectNodes.ToDictionary(node => node, node => CompileGlobs.Qualify(
            options.OutputRoot, evaluated.Root, node.ProjectInstance,
            metadata[node].Binding,
            evaluated.FixedInputs[evaluated.Key(node)],
            reservedForGlobs,
            allOutputFiles, globOutputDirectories, (options.View?.Labels ?? []).Keys, options.DeclaredSources));
        var dynamicPatterns = compileGlobs.Values.SelectMany(patterns => patterns).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return (compileGlobs, dynamicPatterns);
    }

    private static PartitionBoundarySelection SelectPartitionBoundaries(
        EvaluatedGraph evaluated,
        Dictionary<ProjectGraphNode, NodeMetadata> metadata,
        RestoreContract? restore,
        string[] dynamicPatterns,
        SyncOptions options,
        bool packageFreeLockedScope)
    {
        var graph = evaluated.Graph;
        var view = options.View;
        var mappings = options.ResolvedMappings;
        var implementationReferenceNodes = new Lazy<HashSet<ProjectGraphNode>>(() => GraphProjectKind.ImplementationReferenceNodes(graph));
        var boundaries = new Dictionary<ProjectGraphNode, bool>();
        // Qualification executes SDK targets that can mutate ProjectReference items.
        // Export implementation roles from the original static graph.
        var implementationDependencies = graph.ProjectNodes.ToDictionary(node => node, node => ImplementationDependencies(evaluated, metadata, node));
        var qualificationNodes = options.ResolveReferences ? graph.ProjectNodes.Where(node =>
            node.ProjectInstance.GetPropertyValue("Language") == "C#" &&
            CanUseReferenceBoundary(evaluated, metadata, implementationReferenceNodes, boundaries, node)).ToArray() : [];

        var cachedPackages = evaluated.PackageBuild && evaluated.StandardSdkRestore && view?.DefaultPackageLock is not null &&
            (evaluated.PackageIdentities.Count > 0 || packageFreeLockedScope) && !evaluated.Solution && restore is null && mappings.EntryProperties.Count == 0 &&
            evaluated.CustomRestoreDocuments.IsEmpty && dynamicPatterns.Length == 0 &&
            view.GraphBindingLabels.Count == 0 && view.Labels.Count == 0 &&
            graph.ProjectNodes.Select(node => node.ProjectInstance.FullPath).Distinct(StringComparer.Ordinal).Count() == graph.ProjectNodes.Count &&
            graph.ProjectNodes.All(HasProjectLocalAssets);
        var partitionPackages = cachedPackages && evaluated.PlainReferences && qualificationNodes.Length == graph.ProjectNodes.Count && graph.ProjectNodes.Count > 1 &&
            graph.ProjectNodes.All(node => implementationDependencies[node].Length == 0 &&
                node.ProjectInstance.GetPropertyValue("DocumentationFile").Length == 0) &&
            graph.ProjectNodes.Select(node => metadata[node].TargetFramework).Distinct().Count() == 1;

        return new PartitionBoundarySelection(
            implementationReferenceNodes,
            boundaries,
            implementationDependencies,
            qualificationNodes,
            cachedPackages,
            partitionPackages);
    }

    private static bool IsPackageFreeLockedScope(EvaluatedGraph evaluated, SyncOptions options) =>
        // A shared inventory may contain packages outside this group. Require
        // declared native locks and Restore assets with no packages in this closure.
        options.TryInferGroupReferences && options.DeclaredSources is { } sources && evaluated.Restored is not null &&
        evaluated.GroupRestore && evaluated.StandardSdkRestore && evaluated.CustomRestoreDocuments.IsEmpty &&
        options.View is { Labels.Count: 0, GraphBindingLabels.Count: 0, HasBuildInputs: false } &&
        evaluated.Graph.ProjectNodes.All(node =>
        {
            var project = node.ProjectInstance;
            var nativeLock = NuGetLocks.ForProject(project.FullPath);
            return (options.InferReferences || evaluated.HasReviewedReferenceDocuments(node)) &&
                project.GetItems("PackageReference").Count == 0 && HasProjectLocalAssets(node) &&
                File.Exists(nativeLock) && sources.Contains(evaluated.Relative(nativeLock)) &&
                NuGetLocks.PackagePaths(project.FullPath, evaluated.AssetsCache).Length == 0;
        });

    private static bool HasProjectLocalAssets(ProjectGraphNode node)
    {
        var project = node.ProjectInstance;
        var obj = Path.Combine(Path.GetDirectoryName(project.FullPath)!, "obj");
        return (project.FullPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || GraphProjectKind.IsTraversal(project)) &&
            project.GetPropertyValue("ProjectAssetsFile") == Path.Combine(obj, "project.assets.json") &&
            project.GetPropertyValue("MSBuildProjectExtensionsPath").TrimEnd('/', '\\') == obj;
    }

    private static (Dictionary<string, ProjectContract> Declarations, bool SandboxLayout, List<KeyValuePair<string, string>> DependencyCopies) BuildProjectDeclarations(
        EvaluatedGraph evaluated,
        Dictionary<ProjectGraphNode, NodeMetadata> metadata,
        Dictionary<ProjectGraphNode, string[]> compileGlobs,
        PartitionBoundarySelection selection,
        Dictionary<ProjectGraphNode, ResolvedGraphInputs>? resolved,
        Dictionary<string, string>? copySources,
        bool inferUnqualifiedCopies)
    {
        var packaging = new PackagingOutputs(evaluated.Graph, evaluated.Relative);
        var declarations = new Dictionary<string, ProjectContract>(StringComparer.Ordinal);
        var sandboxFolders = new SandboxProjectFolders();
        var sandboxLayout = true;
        var dependencyCopies = new List<KeyValuePair<string, string>>();
        foreach (var group in evaluated.Graph.ProjectNodes.GroupBy(node => metadata[node].RelativePath)
            .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            // Including the union makes an absent global property explicit. This
            // prevents an outer-node selector from also matching an inner node.
            var selectorKeys = group.SelectMany(node => node.ProjectInstance.GlobalProperties.Keys)
                .Where(key => (!evaluated.EvaluationProperties.ContainsKey(key) || evaluated.Properties.ContainsKey(key)) && (!evaluated.Solution || !GraphSolutions.DerivedProperty(key)))
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
            var configurations = group.OrderBy(evaluated.Key, StringComparer.Ordinal).Select(node =>
            {
                var info = metadata[node];
                var useBoundary = CanUseReferenceBoundary(evaluated, metadata, selection.ImplementationReferenceNodes, selection.Boundaries, node);
                var key = evaluated.Key(node);
                var outputs = evaluated.Outputs[key];
                var packFiles = packaging.PackFiles(node, outputs);
                var globs = compileGlobs[node];
                var compiledGlobs = globs.Length == 0 ? [] : globs.Select(GraphSourcePattern.Compile).ToArray();
                var nodeInputs = compiledGlobs.Length == 0
                    ? evaluated.Inputs[key]
                    : evaluated.Inputs[key].Where(path => !compiledGlobs.Any(compiled => compiled.Matches(path))).ToArray();
                return new ProjectConfiguration(
                    Properties: selectorKeys.ToDictionary(k => k, k => node.ProjectInstance.GlobalProperties.TryGetValue(k, out var value) ? value : ""),
                    Inputs: nodeInputs,
                    OutputDirectories: info.OutputDirectories,
                    ReferenceBoundary: useBoundary,
                    DependencyCopies: useBoundary
                        ? DependencyCopies(evaluated, metadata, resolved, copySources, node, inferUnqualifiedCopies)
                        : new Dictionary<string, string>(),
                    OutputFiles: outputs,
                    ImplementationDependencies: selection.ImplementationDependencies[node],
                    CompilerReference: CompilerReference(evaluated, metadata, node),
                    CompilerReferences: CompilerReferences(evaluated, metadata, selection.ImplementationReferenceNodes, selection.Boundaries, resolved, node),
                    CompilerReferencesComplete: resolved?.ContainsKey(node) == true || info.Binding.CompilerReferencesComplete,
                    CompileGlobs: globs.Length == 0 ? null : globs,
                    PackOutputFiles: packFiles.Length == 0 ? null : packFiles,
                    PublishDirectory: packaging.PublishDirectory(node));
            }).ToArray();
            sandboxLayout = sandboxLayout && configurations.Length == 1 &&
                sandboxFolders.TryAdd(group.Key, configurations[0].OutputDirectories);
            foreach (var configured in configurations)
            {
                dependencyCopies.AddRange(configured.DependencyCopies!);
            }
            declarations.Add(group.Key, new ProjectContract([], [], Configurations: configurations));
        }
        return (declarations, sandboxLayout, dependencyCopies);
    }

    private static (string[] InputDirectories, string[] TemporaryDirectories) CollectWorkspaceDirectories(
        EvaluatedGraph evaluated,
        Dictionary<ProjectGraphNode, NodeMetadata> metadata,
        WorkspaceView? view)
    {
        var inputDirectories = metadata.Values.SelectMany(info => info.Binding.InputDirectories)
            .Concat(view?.InputTrees.Keys.AsEnumerable() ?? [])
            .Select(WorkspaceView.Safe).Distinct().Order(StringComparer.Ordinal).ToArray();
        foreach (var directory in inputDirectories)
        {
            if (!Directory.Exists(Path.Combine(evaluated.Root, directory)))
            {
                throw new InvalidDataException("Declared input directory must exist during sync: " + directory);
            }
        }
        var temporaryDirectories = evaluated.Graph.ProjectNodes
            .Where(node => GraphProjectKind.HasAssembly(node.ProjectInstance) || GraphProjectKind.IsNoTargets(node.ProjectInstance))
            .SelectMany(node => metadata[node].TemporaryDirectories)
            .Distinct().Order(StringComparer.Ordinal).ToArray();
        return (inputDirectories, temporaryDirectories);
    }

    private static ReferenceQualification ChooseQualificationMode(
        EvaluatedGraph evaluated,
        PartitionBoundarySelection selection,
        SyncOptions options,
        string[] shared,
        RestoreAssets restorePlan)
    {
        if (!options.InferReferences && !options.TryInferGroupReferences)
        {
            return ReferenceQualification.FullBuild;
        }
        var graph = evaluated.Graph;
        if (!options.InferReferences && graph.ProjectNodes.Any(node => !evaluated.HasReviewedReferenceDocuments(node)))
        {
            return ReferenceQualification.FullBuild;
        }
        var declaredSources = options.DeclaredSources;
        var isolatedProjects = selection.CachedPackages && selection.QualificationNodes.Length == graph.ProjectNodes.Count &&
            graph.ProjectNodes.All(node => node.ProjectReferences.Count == 0 && graph.EntryPointNodes.Contains(node) &&
                File.Exists(NuGetLocks.ForProject(node.ProjectInstance.FullPath)));
        var directReferences = selection.PartitionPackages && graph.ProjectNodes.All(node =>
            node.ProjectInstance.GetPropertyValue("DisableTransitiveProjectReferences") == "true" &&
            node.ProjectInstance.GetPropertyValue("TargetRefPath").Length != 0 &&
            (node.ProjectInstance.GetPropertyValue("CopyLocalLockFileAssemblies") != "true" || graph.EntryPointNodes.Contains(node)));
        if ((!isolatedProjects && !directReferences) || declaredSources is null ||
            options.ResolvedMappings.Properties.Keys.Any(key => key is not ("DisableTransitiveProjectReferences" or "EnableSourceControlManagerQueries") &&
                !(evaluated.LockedStaticRestore && key == "RestoreUseStaticGraphEvaluation")))
        {
            return RejectInference("Reference inference requires declared, locked SDK projects without project references or a supported single-framework graph with direct references");
        }
        if (InvalidCompileSource(evaluated, declaredSources, shared) is { } invalid)
        {
            return RejectInference("Reference inference requires declared C# files to be Compile inputs outside shared inputs and definitions: " + invalid);
        }
        if (restorePlan == RestoreAssets.PackageStore)
        {
            return RejectInference("Reference inference requires plain managed NuGet libraries");
        }
        return isolatedProjects ? ReferenceQualification.SdkReferences : ReferenceQualification.DirectProjectReferences;

        ReferenceQualification RejectInference(string diagnostic)
        {
            if (options.InferReferences)
            {
                throw new InvalidDataException(diagnostic);
            }
            // Group preparation staged real sources, so this closure can
            // still run the ordinary private qualification Build.
            return ReferenceQualification.FullBuild;
        }
    }

    private static string? InvalidCompileSource(EvaluatedGraph evaluated, IReadOnlySet<string> declaredSources, string[] shared) =>
        declaredSources.Where(path => path.EndsWith(".cs", StringComparison.Ordinal) &&
            (!evaluated.CompilerSources.ContainsKey(path) || evaluated.Definitions.ContainsKey(path) || shared.Contains(path)))
            .Order(StringComparer.Ordinal).FirstOrDefault();

    private static string[] ImplementationDependencies(EvaluatedGraph evaluated, Dictionary<ProjectGraphNode, NodeMetadata> metadata, ProjectGraphNode node)
    {
        var binding = metadata[node].Binding;
        foreach (var path in binding.ImplementationDependencies)
        {
            WorkspaceView.Safe(path);
            if (!node.ProjectReferences.Any(dependency => metadata[dependency].RelativePath == path))
            {
                throw new InvalidDataException("Implementation dependency must be a direct ProjectReference: " + path);
            }
        }
        var analyzers = node.ProjectInstance.GetItems("ProjectReference")
            .Where(item => item.GetMetadataValue("OutputItemType").Equals("Analyzer", StringComparison.OrdinalIgnoreCase))
            .Select(item => evaluated.Relative(Path.GetFullPath(item.EvaluatedInclude.Replace('\\', '/'), Path.GetDirectoryName(node.ProjectInstance.FullPath)!)))
            // Outer SDK dispatchers evaluate these items but schedule only
            // their inner builds. Each inner node owns its analyzer edges.
            .Where(path => node.ProjectReferences.Any(dependency => metadata[dependency].RelativePath == path));
        return binding.ImplementationDependencies.Concat(analyzers).Distinct().Order(StringComparer.Ordinal).ToArray();
    }

    private static IEnumerable<string> CompilerProducts(EvaluatedGraph evaluated, ProjectGraphNode current)
    {
        var outputDirs = new[] { "OutputPath", "IntermediateOutputPath" }
            .Where(name => current.ProjectInstance.GetPropertyValue(name).Length != 0)
            .Select(name => PackagingOutputs.OutputDirectory(current.ProjectInstance, name));
        var declaredOutputs = evaluated.Outputs[evaluated.Key(current)].Select(value => Path.GetFullPath(value, evaluated.Root));
        return RulesMSBuild.GraphCompilerReferences.CompilerProducts(current.ProjectInstance, outputDirs, declaredOutputs);
    }

    private static string? CompilerReference(EvaluatedGraph evaluated, Dictionary<ProjectGraphNode, NodeMetadata> metadata, ProjectGraphNode node)
    {
        var expression = metadata[node].Binding.CompilerReference;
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
        Dictionary<ProjectGraphNode, NodeMetadata> metadata,
        Lazy<HashSet<ProjectGraphNode>> implementationReferenceNodes,
        Dictionary<ProjectGraphNode, bool> boundaries,
        Dictionary<ProjectGraphNode, ResolvedGraphInputs>? resolved,
        ProjectGraphNode node)
    {
        var info = metadata[node];
        var binding = info.Binding;
        if (binding.CompilerReferencesComplete && binding.ReferenceBoundary != true ||
            (binding.CompilerReferences.Count != 0 || binding.CompilerReferencesComplete) && !CanUseReferenceBoundary(evaluated, metadata, implementationReferenceNodes, boundaries, node))
        {
            throw new InvalidDataException("Consumer compiler references require a reviewed reference boundary: " + info.RelativePath);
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
                throw new InvalidDataException("Explicit compiler references differ from SDK selection: " + info.RelativePath);
            }
            return selection.CompilerReferences;
        }
        return result;
    }

    private static bool CanUseReferenceBoundary(
        EvaluatedGraph evaluated,
        Dictionary<ProjectGraphNode, NodeMetadata> metadata,
        Lazy<HashSet<ProjectGraphNode>> implementationReferenceNodes,
        Dictionary<ProjectGraphNode, bool> boundaries,
        ProjectGraphNode node)
    {
        if (boundaries.TryGetValue(node, out var boundary))
        {
            return boundary;
        }
        var info = metadata[node];
        var binding = info.Binding;
        if (binding.DependencyCopies.Count != 0 && binding.ReferenceBoundary != true)
        {
            throw new InvalidDataException("Explicit dependency copies require a reviewed reference boundary: " + info.RelativePath);
        }
        // F# consumers can use inline bodies and optimization metadata from
        // implementation assemblies. Reference-assembly equality alone does
        // not establish a safe dependency boundary for this graph closure.
        if (implementationReferenceNodes.Value.Contains(node))
        {
            if (binding.ReferenceBoundary == true)
            {
                throw new InvalidDataException("F# and C++/CLI graphs require implementation dependency fingerprints: " + info.RelativePath);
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
                throw new InvalidDataException("Reviewed reference boundary requires standard managed outputs without publish transforms: " + info.RelativePath);
            }
            return boundaries[node] = binding.ReferenceBoundary == true && supported;
        }
        return boundaries[node] = GraphProjectKind.HasAssembly(node.ProjectInstance) &&
            evaluated.Dependencies(node).Append(node).All(current =>
            {
                var currentBinding = metadata[current].Binding;
                return !current.ProjectInstance.GetPropertyValue("UsingMicrosoftNETSdkRazor").Equals("true", StringComparison.OrdinalIgnoreCase) &&
                    currentBinding.Documents.Count == 0 &&
                    currentBinding.InputItems.Count == 0 &&
                    currentBinding.OutputFiles.Length == 0 &&
                    new[] { "PublishTrimmed", "PublishReadyToRun", "PublishAot", "PublishSingleFile" }.All(property =>
                        !current.ProjectInstance.GetPropertyValue(property).Equals("true", StringComparison.OrdinalIgnoreCase)) &&
                    current.ProjectInstance.GetItems("ProjectReference").All(item =>
                        item.GetMetadataValue("OutputItemType").Length == 0 &&
                        item.GetMetadataValue("Targets").Length == 0 &&
                        item.GetMetadataValue("ReferenceOutputAssembly") is "" or "true" &&
                        item.GetMetadataValue("Private") is "" or "true") &&
                    (current == node || current.ProjectInstance.GetPropertyValue("OutputType").Equals("Library", StringComparison.OrdinalIgnoreCase) ||
                        evaluated.Grouped && GraphProjectKind.IsReferenceExecutable(current.ProjectInstance)) &&
                    current.ProjectInstance.GetItems("PackageReference").Count == 0 &&
                    (!GraphProjectKind.HasAssembly(current.ProjectInstance) || HasStandardSymbols(current)) &&
                    current.ProjectInstance.GetItems("EmbeddedResource").Count == 0 &&
                    MSBuildPolicy.TrackedFileItemKinds.SelectMany(current.ProjectInstance.GetItems).All(item =>
                        item.GetMetadataValue("CopyToOutputDirectory") is "" or "Never" &&
                        item.GetMetadataValue("CopyToPublishDirectory") is "" or "Never");
            });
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
        Dictionary<ProjectGraphNode, NodeMetadata> metadata,
        Dictionary<ProjectGraphNode, ResolvedGraphInputs>? resolved,
        Dictionary<string, string>? copySources,
        ProjectGraphNode node,
        bool inferUnqualifiedCopies)
    {
        var copies = new Dictionary<string, string>(StringComparer.Ordinal);
        var project = node.ProjectInstance;
        var directory = Path.GetDirectoryName(project.FullPath)!;
        var output = Path.GetDirectoryName(Path.GetFullPath(project.GetPropertyValue("TargetPath"), directory))!;
        var publish = project.GetPropertyValue("PublishDir");
        var destinations = publish.Length == 0 ? new[] { output } : new[] { output, PackagingOutputs.OutputDirectory(project, "PublishDir") };
        var binding = metadata[node].Binding;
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
                return selection.DependencyCopies.Keys.ToDictionary(destination => destination, destination => copySources[destination], StringComparer.Ordinal);
            }
            return selection.DependencyCopies;
        }
        // Source projection inventories files before qualification. The
        // conservative fallback can include ambiguous copies in multitargeted
        // graphs, which private qualification will resolve before publication.
        if (!inferUnqualifiedCopies)
        {
            return copies;
        }
        var dependencies = RuntimeDependencies(node).Where(current => GraphProjectKind.HasAssembly(current.ProjectInstance));
        if (evaluated.Grouped)
        {
            // A grouped ProjectGraph includes every inner build of a referenced
            // outer node. Never stage a different framework's reference as a
            // runtime DLL when the SDK could otherwise choose a compatible TFM.
            dependencies = dependencies.GroupBy(current => metadata[current].RelativePath, StringComparer.Ordinal).Select(group =>
            {
                if (group.Count() == 1)
                {
                    return group.First();
                }
                return group.SingleOrDefault(current => metadata[current].TargetFramework == metadata[node].TargetFramework)
                    ?? throw new InvalidDataException($"Grouped runtime copy requires a matching target framework: {group.Key} ({metadata[node].TargetFramework})");
            });
        }
        foreach (var dependency in dependencies.OrderBy(evaluated.Key, StringComparer.Ordinal))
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
