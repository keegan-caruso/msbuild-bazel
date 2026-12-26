using System.Collections.Concurrent;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Execution;
using Microsoft.Build.Graph;

namespace RulesMSBuild.GraphBuild;

internal sealed class GraphInputs : IDisposable
{
    private readonly ProjectCollection collection;
    private readonly OutputOwnership<ProjectGraphNode> ownership;
    private readonly ConcurrentDictionary<ProjectInstance, string[]> imports = new(ReferenceEqualityComparer.Instance);
    private readonly PartitionReferenceCache partitionReferenceCache = new();
    private readonly GraphContract contract;
    private readonly Dictionary<string, string> inputDigests;
    private readonly HashSet<string> readOnlyLinks = new(StringComparer.Ordinal);
    private readonly bool readOnlyPackages;
    private readonly Dictionary<string, string> resolvedInputs;
    private readonly HashSet<string> sharedPaths;
    private readonly Dictionary<string, string> helperOutputs;
    private readonly HashSet<string> helperOutputPaths;
    private readonly Dictionary<string, string[]> packagePathAliases;
    private readonly Dictionary<string, bool> verifiedPackageAliases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> packageAliasDigests = new(StringComparer.Ordinal);
    private readonly Dictionary<ProjectGraphNode, ProjectContract> projects = [];
    private readonly Dictionary<ProjectGraphNode, string[]> nodeOutputDirectories = [];
    private readonly Dictionary<ProjectGraphNode, string[]> nodeDeclaredOutputFiles = [];
    private readonly Dictionary<ProjectGraphNode, string[]> nodeCompilerProducts = [];
    private readonly List<ProjectConfiguration> packaging = [];
    private readonly Lazy<HashSet<ProjectGraphNode>> implementationReferenceNodes;
    private readonly HashSet<string> declaredRestore;
    internal double EvaluationSeconds
    {
        get;
    }
    internal double InputHashSeconds
    {
        get;
    }
    internal ContractFiles Files
    {
        get;
    }
    internal ProjectGraph Graph
    {
        get;
    }
    internal ProjectCollection Collection => collection;
    internal bool OwnedOnly => contract.OwnedOnly;

    internal GraphInputs(
        GraphContract contract,
        string root,
        string sdkRoot,
        bool restored = false,
        RestoredInputs? prepared = null,
        string? debugSourceRoot = null,
        IReadOnlyDictionary<string, string>? links = null,
        IReadOnlyDictionary<string, string>? verifiedDigests = null,
        bool captureInputDigests = true)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        Files = new(root, sdkRoot, links);
        helperOutputs = Files.ResolveInputs((contract.CppCliHelpers ?? []).Values.SelectMany(helper => helper.Outputs)
            .Where(path => File.Exists(Files.Resolve(path))));
        helperOutputPaths = helperOutputs.Values.ToHashSet(StringComparer.Ordinal);
        GraphTrees.Verify(contract, Files);
        contract = CompileGlobInputs.Expand(contract, Files);
        this.contract = contract;
        declaredRestore = (contract.Restore?.Outputs ?? []).ToHashSet(StringComparer.Ordinal);
        string sdk;
        Dictionary<string, string> properties;
        EvaluationContext evaluationContext;
        Dictionary<string, string> resolvedShared;
        using (GraphProfile.Measure("evaluationSetup"))
        {
            resolvedShared = Files.ResolveInputs(contract.SharedInputs);
            sharedPaths = resolvedShared.Values.ToHashSet(StringComparer.Ordinal);
            packagePathAliases = sharedPaths.Where(path => path.StartsWith(Path.Combine(Files.Root, ".nuget") + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                .GroupBy(path => path, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
            foreach (var path in sharedPaths)
            {
                if (!File.Exists(path))
                {
                    throw new InvalidDataException("Declared graph input is missing: " + path);
                }
            }
            if (contract.Version is < 1 or > GraphContract.MaxVersion || contract.Projects.Count == 0)
            {
                throw new InvalidDataException($"Expected graph contract version 1..{GraphContract.MaxVersion} with explicit project inputs and outputs");
            }
            sdk = Path.Combine(sdkRoot, "sdk", contract.SdkVersion);
            if (!Directory.Exists(sdk))
            {
                throw new InvalidDataException("Selected SDK is missing: " + contract.SdkVersion);
            }
            Environment.SetEnvironmentVariable("MSBUILD_EXE_PATH", Path.Combine(sdk, "MSBuild.dll"));
            Environment.SetEnvironmentVariable("MSBuildSDKsPath", Path.Combine(sdk, "Sdks"));
            collection = new ProjectCollection();
            properties = new Dictionary<string, string>(contract.Properties, StringComparer.OrdinalIgnoreCase);
            if (properties.Keys.Any(MSBuildPolicy.IsOwnedBuildProperty))
            {
                throw new InvalidDataException("SDK host paths, PathMap and UseSharedCompilation are controlled by the graph runner");
            }
            if (debugSourceRoot is not null && (!Path.IsPathFullyQualified(debugSourceRoot) || debugSourceRoot.IndexOfAny([',', '=', ';', '\r', '\n']) >= 0))
            {
                throw new InvalidDataException("Debug source root must be an absolute directory without PathMap separators");
            }
            var sourceDestination = debugSourceRoot is null ? "/_/workspace" : Path.TrimEndingDirectorySeparator(debugSourceRoot).Replace('\\', '/');
            properties["PathMap"] = links is null || contract.PackageDigests is { Length: > 0 } ? Files.Root + "=" + sourceDestination + "," + Files.Sdk + "=/_/sdk" :
                Files.Sdk + "=/_/sdk," + Files.Root + "=" + sourceDestination;
            properties["UseSharedCompilation"] = "false";
            properties["NETCoreSdkBundledVersionsProps"] = MSBuildPolicy.BundledVersionsProps(sdk);
            evaluationContext = EvaluationContext.Create(EvaluationContext.SharingPolicy.Shared);
        }
        var allocatedBefore = GraphProfile.Enabled ? GC.GetTotalAllocatedBytes(precise: true) : 0;
        using (GraphProfile.Measure("projectEvaluation"))
        {
            GraphSolutions.Validate(Files.Root, contract.Entries ?? [contract.Entry], contract.Properties.Keys.Concat((contract.EntryProperties ?? []).Values.SelectMany(values => values.Keys)));
            Graph = new ProjectGraph((contract.Entries ?? [contract.Entry]).Select(entry => new ProjectGraphEntryPoint(Files.ResolveInput(entry), GraphEntryProperties.For(entry, properties, contract.EntryProperties ?? []))), collection,
                (path, globals, projects) =>
                {
                    var external = contract.ExternalProjects?.ContainsKey(RelativePathComponents.LogicalRelative(Files.Root, path)) == true;
                    var options = new ProjectOptions
                    {
                        GlobalProperties = globals,
                        ProjectCollection = projects,
                        // Graph builds do not need IDE-only items from inactive conditions.
                        LoadSettings = ProjectLoadSettings.DoNotEvaluateElementsWithFalseCondition,
                        EvaluationContext = evaluationContext
                    };
                    ProjectInstance instance;
                    using (GraphProfile.Measure(external ? "externalProjectLoad" : contract.ExternalProjects is not null ? "partitionProjectLoad" : "projectLoad"))
                    {
                        instance = ProjectInstance.FromFile(path, options);
                        AnalyzerConfigs.Bound(instance, Files.Root, Files.Sdk);
                    }
                    var imported = instance.ImportPaths;
                    if (OwnedOnly)
                    {
                        PartitionReferences.Bind(instance, contract, Files, partitionReferenceCache);
                    }
                    if (external)
                    {
                        // Keep the SDK ProjectReference protocol without invoking CoreBuild.
                        instance.SetProperty("BuildDependsOn", "GetTargetPath");
                    }
                    // Transfer targets and task registrations to out-of-process nodes.
                    instance.TranslateEntireState = true;
                    using (GraphProfile.Measure("importCapture"))
                    {
                        imports[instance] = imported.Distinct().ToArray();
                    }
                    return instance;
                });
        }
        if (GraphProfile.Enabled)
        {
            GraphProfile.RecordBytes("projectEvaluation", GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore);
        }
        if (debugSourceRoot is not null && Graph.ProjectNodes.Any(node => !node.ProjectInstance.GetPropertyValue("Configuration").Equals("Debug", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("Debug source root requires Debug configuration for every graph node");
        }
        implementationReferenceNodes = new(() => GraphProjectKind.ImplementationReferenceNodes(Graph));
        using (GraphProfile.Measure("configurationSelection"))
        {
            foreach (var node in Graph.ProjectNodes)
            {
                projects.Add(node, restored ? RestoreInputs(node, Select(node)) : Select(node));
            }
        }
        readOnlyPackages = prepared?.ReadOnlyPackages == true;
        Dictionary<string, string> outputPaths;
        using (GraphProfile.Measure("inputPathValidation"))
        {
            resolvedInputs = new Dictionary<string, string>(resolvedShared, StringComparer.Ordinal);
            var projectOnly = projects.Values.SelectMany(p => p.Inputs).Where(path => !resolvedShared.ContainsKey(path));
            foreach (var (relative, resolved) in Files.ResolveInputs(projectOnly))
            {
                resolvedInputs[relative] = resolved;
            }
            outputPaths = Files.ResolveInputs(projects.Values.SelectMany(project => project.OutputDirectories.Concat(project.OutputFiles ?? [])), allowInputLinks: false);
            foreach (var node in Graph.ProjectNodes)
            {
                var declaration = For(node);
                nodeOutputDirectories[node] = declaration.OutputDirectories.Select(path => outputPaths[path]).ToArray();
                nodeDeclaredOutputFiles[node] = (declaration.OutputFiles ?? []).Select(path => outputPaths[path]).ToArray();
            }
        }
        using (GraphProfile.Measure("nodeValidation"))
        {
            foreach (var node in Graph.ProjectNodes)
            {
                Validate(node);
            }
        }
        using (GraphProfile.Measure("outputOwnershipIndex"))
        {
            ownership = new(Files.Root,
                Graph.ProjectNodes.SelectMany(node => nodeOutputDirectories[node].Select(path => (node, path))),
                Graph.ProjectNodes.SelectMany(node => nodeDeclaredOutputFiles[node].Select(path => (node, path))),
                resolvedInputs.Values);
        }
        using (GraphProfile.Measure("outputOwnershipValidation"))
        {
            ownership.Validate();
        }
        EvaluationSeconds = timer.Elapsed.TotalSeconds;
        timer.Restart();
        inputDigests = new Dictionary<string, string>(StringComparer.Ordinal);
        if (captureInputDigests)
        {
            foreach (var (relative, physical) in resolvedInputs.Concat(helperOutputs).DistinctBy(pair => pair.Key))
            {
                if (Files.IsReadOnlyLink(relative))
                {
                    readOnlyLinks.Add(relative);
                    continue;
                }
                inputDigests[relative] = prepared?.Digests.GetValueOrDefault(relative) ??
                    verifiedDigests?.GetValueOrDefault(relative) ??
                    ContractFiles.InputDigest(physical);
            }
        }
        InputHashSeconds = timer.Elapsed.TotalSeconds;
    }

    internal IEnumerable<string> SharedFiles => sharedPaths.Concat(helperOutputs.Values);
    internal IEnumerable<string> ProjectFiles(ProjectGraphNode node) => For(node).Inputs.Select(path => resolvedInputs[path]);

    internal bool IsExternal(ProjectGraphNode node) => contract.ExternalProjects?.ContainsKey(Relative(node)) == true;

    internal ProjectContract For(ProjectGraphNode node) => projects[node];

    private ProjectContract Select(ProjectGraphNode node)
    {
        if (!contract.Projects.TryGetValue(Relative(node), out var project))
        {
            throw new InvalidDataException("Missing project contract: " + Relative(node));
        }
        if (project.Configurations is null)
        {
            return project;
        }
        if (contract.Version is < 2 or > GraphContract.MaxVersion || project.OutputDirectories.Length != 0 || project.OutputFiles?.Length > 0 || project.ReferenceBoundary || project.DependencyCopies?.Count > 0 || project.ImplementationDependencies?.Length > 0 || project.CompilerReference is not null || project.CompilerReferences?.Count > 0 || project.CompilerReferencesComplete)
        {
            throw new InvalidDataException($"Configured projects require version 2..{GraphContract.MaxVersion} and configuration-owned outputs: " + Relative(node));
        }
        var matches = project.Configurations.Where(configuration => configuration.Properties.Count != 0 &&
            configuration.Properties.All(property =>
                (node.ProjectInstance.GlobalProperties.TryGetValue(property.Key, out var value) ? value : "") == property.Value)).ToArray();
        if (matches.Length != 1)
        {
            throw new InvalidDataException("Expected exactly one configuration contract for " + ConfiguredProjectKey.Create(node.ProjectInstance) + "; matched " + matches.Length);
        }
        var selected = matches[0];
        if (selected.PackOutputFiles is not null || selected.PublishDirectory is not null)
        {
            packaging.Add(selected);
        }
        return new ProjectContract(project.Inputs.Concat(selected.Inputs).Distinct().ToArray(),
            selected.OutputDirectories, selected.ReferenceBoundary, selected.DependencyCopies, OutputFiles: selected.OutputFiles, ImplementationDependencies: selected.ImplementationDependencies, CompilerReference: selected.CompilerReference, CompilerReferences: selected.CompilerReferences, CompilerReferencesComplete: selected.CompilerReferencesComplete, CompileGlobs: (project.CompileGlobs ?? []).Concat(selected.CompileGlobs ?? []).ToArray());
    }

    private ProjectContract RestoreInputs(ProjectGraphNode node, ProjectContract project)
    {
        var instance = node.ProjectInstance;
        var relativeNode = Relative(node);
        var assets = instance.GetPropertyValue("ProjectAssetsFile");
        var extensions = instance.GetPropertyValue("MSBuildProjectExtensionsPath");
        // VC imports set an extensions directory even when only the verified
        // helper owns NuGet assets. Traversal projects can omit both paths.
        if (contract.CppCliHelpers?.TryGetValue(relativeNode, out var helper) == true)
        {
            CppHelperBinding.ValidateNode(Files.Root, instance, helper.Project, helper.TargetFramework, helper.RuntimeIdentifier);
            if (assets.Length == 0)
            {
                return project;
            }
        }
        else if (CppHelperBinding.IsNativeProject(relativeNode) && CppHelperBinding.HasHelperTarget(instance))
        {
            throw new InvalidDataException("Missing C++/CLI helper contract: " + relativeNode);
        }
        if (assets.Length == 0 && extensions.Length == 0)
        {
            return project;
        }
        var directory = Path.GetDirectoryName(instance.FullPath)!;
        var generated = new[]
        {
            Path.GetFullPath(assets, directory),
            Path.Combine(Path.GetFullPath(extensions, directory), Path.GetFileName(instance.FullPath) + ".nuget.g.props"),
            Path.Combine(Path.GetFullPath(extensions, directory), Path.GetFileName(instance.FullPath) + ".nuget.g.targets"),
        };
        var relative = generated.Select(path => RelativePathComponents.LogicalRelative(Files.Root, path)).ToArray();
        foreach (var path in relative)
        {
            if (!File.Exists(Files.Resolve(path)))
            {
                throw new InvalidDataException("Missing evaluated graph Restore output: " + path);
            }
        }
        var diagnostics = new[] { Path.GetFileName(instance.FullPath) + ".nuget.dgspec.json", "project.nuget.cache" }
            .Select(name => Path.Combine(Path.GetFullPath(extensions, directory), name))
            .Where(File.Exists).Select(path => RelativePathComponents.LogicalRelative(Files.Root, path));
        var sharedImports = imports[instance].Select(path => RelativePathComponents.LogicalRelative(Files.Root, path))
            .Where(declaredRestore.Contains);
        return project with
        {
            Inputs = project.Inputs.Concat(relative).Concat(diagnostics).Concat(sharedImports).Distinct().ToArray()
        };
    }

    internal string Relative(ProjectGraphNode node) => RelativePathComponents.LogicalRelative(Files.Root, node.ProjectInstance.FullPath);
    internal IEnumerable<string> OutputDirectories(ProjectGraphNode node) => nodeOutputDirectories[node];
    internal IEnumerable<string> PublishDirectories => packaging.Select(configuration => configuration.PublishDirectory).OfType<string>().Select(Files.Resolve);

    // Outer multi-targeting projects and NoBuild handoffs may bypass snapshot
    // capture. Verify their products too, before reporting successful execution.
    internal void VerifyPackagingOutputs(string target)
    {
        if (target == "Pack")
        {
            foreach (var file in packaging.SelectMany(configuration => configuration.PackOutputFiles ?? []))
            {
                if (!File.Exists(Files.Resolve(file)))
                {
                    throw new InvalidDataException("Missing SDK Pack output: " + file);
                }
            }
        }
        if (target == "Publish")
        {
            foreach (var directory in PublishDirectories)
            {
                if (!Directory.Exists(directory) || !Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    throw new InvalidDataException("Missing SDK Publish output: " + directory);
                }
            }
        }
    }

    internal IEnumerable<string> DeclaredOutputFiles(ProjectGraphNode node) => nodeDeclaredOutputFiles[node];

    private IEnumerable<string> CompilerProducts(ProjectGraphNode node)
    {
        if (!nodeCompilerProducts.TryGetValue(node, out var cached))
        {
            cached = RulesMSBuild.GraphCompilerReferences.CompilerProducts(
                node.ProjectInstance,
                nodeOutputDirectories[node],
                nodeDeclaredOutputFiles[node]).ToArray();
            nodeCompilerProducts[node] = cached;
        }
        return cached;
    }

    // A complete inventory is reviewed at sync and checked against the SDK's
    // resolved compiler inputs before publishing each newly built snapshot.
    internal void VerifyCompilerReferences(ProjectGraphNode node, ProjectInstance? state)
    {
        if (!For(node).CompilerReferencesComplete)
        {
            return;
        }
        if (state is null)
        {
            throw new InvalidDataException("Missing post-build compiler state: " + Relative(node));
        }
        VerifyCompilerReferences(node, state.GetItems("ReferencePathWithRefAssemblies").Select(item => item.EvaluatedInclude));
    }

    internal void VerifyCompilerReferences(ProjectGraphNode node, IEnumerable<string> references)
    {
        if (!For(node).CompilerReferencesComplete)
        {
            return;
        }
        using var timing = GraphProfile.Measure("compilerReferenceVerification");
        var selected = new HashSet<string>(StringComparer.Ordinal);
        var allowed = For(node).Inputs.Select(path => resolvedInputs[path]).ToHashSet(StringComparer.Ordinal);
        foreach (var item in references)
        {
            var path = Path.GetFullPath(item.Replace('\\', '/'), Path.GetDirectoryName(node.ProjectInstance.FullPath)!);
            if (OutputOwner(path) is not null || OwnedOnly && Files.IsExternalReference(path))
            {
                selected.Add(path);
            }
            else if (!allowed.Contains(path) && !sharedPaths.Contains(path) && !path.StartsWith(Files.Sdk + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Undeclared compiler input: " + Relative(node) + " -> " + path);
            }
        }
        var declared = (For(node).CompilerReferences ?? []).Values.Select(Files.Resolve).ToHashSet(StringComparer.Ordinal);
        if (!selected.SetEquals(declared))
        {
            throw new InvalidDataException("Complete compiler references differ from SDK selection: " + Relative(node) +
                "; missing: " + string.Join(", ", selected.Except(declared).Order(StringComparer.Ordinal)) +
                "; unused: " + string.Join(", ", declared.Except(selected).Order(StringComparer.Ordinal)));
        }
    }

    internal bool OwnsOutput(ProjectGraphNode node, string path) => OutputOwner(path) == node;
    internal ProjectGraphNode? OutputOwner(string path) => ownership.Owner(path);

    internal bool IsDeclaredCopyInput(string path) =>
        sharedPaths.Contains(path) && (path.StartsWith(Path.Combine(Files.Root, ".nuget") + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            OwnedOnly && Files.IsExternalReference(path));

    internal void VerifyUnchangedInputs()
    {
        // Writable inputs still need a fresh byte/path pass. Packages verified
        // before execution may only skip it while their mount remains read-only.
        CompileGlobInputs.VerifyUnchanged(contract, Files);
        GraphTrees.Verify(contract, Files);
        GraphDirectories.Prepare(contract, Files, create: false);
        if (readOnlyPackages)
        {
            ReadOnlyPackageTree.RequireReadOnly(Path.Combine(Files.Root, ".nuget"));
        }
        var currentPaths = Files.ResolveInputs(inputDigests.Keys.Concat(readOnlyLinks));
        foreach (var relative in readOnlyLinks)
        {
            if (!Files.IsReadOnlyLink(relative))
            {
                throw new InvalidDataException("Build modified a declared input: " + relative);
            }
        }
        foreach (var (relative, digest) in inputDigests)
        {
            if (readOnlyPackages && PreparedPackageStaging.Contains(relative))
            {
                continue;
            }
            if (ContractFiles.InputDigest(currentPaths[relative]) != digest)
            {
                throw new InvalidDataException("Build modified a declared input: " + relative);
            }
        }
    }

    private void Validate(ProjectGraphNode node)
    {
        var relative = Relative(node);
        if (CppHelperBinding.IsNativeProject(relative) &&
            contract.CppCliHelpers?.ContainsKey(relative) != true &&
            CppHelperBinding.HasHelperTarget(node.ProjectInstance))
        {
            throw new InvalidDataException("Missing C++/CLI helper contract: " + relative);
        }
        var declaration = For(node);
        if (declaration.ReferenceBoundary && implementationReferenceNodes.Value.Contains(node))
        {
            throw new InvalidDataException("F# and C++/CLI graphs require implementation dependency fingerprints: " + relative);
        }
        if (declaration.ImplementationDependencies?.Length > 0)
        {
            contract.RequireVersion(3, "Implementation dependencies");
        }
        if (declaration.CompilerReferencesComplete && (contract.Version < 10 || !declaration.ReferenceBoundary))
        {
            throw new InvalidDataException("Complete compiler references require graph contract version 10 and a reviewed reference boundary");
        }
        var compilerReference = declaration.CompilerReference;
        foreach (var (producer, artifact) in declaration.CompilerReferences ?? [])
        {
            if (contract.Version < 8 || !declaration.ReferenceBoundary)
            {
                throw new InvalidDataException("Consumer compiler references require graph contract version 8 and a reviewed reference boundary");
            }
            if (OwnedOnly && contract.ExternalProjects!.TryGetValue(producer, out var external) &&
                artifact == external.ReferenceInput && sharedPaths.Contains(Files.Resolve(artifact)))
            {
                continue;
            }
            RulesMSBuild.GraphCompilerReferences.ValidateConsumer(node, Files.ResolveInput(producer), Files.Resolve(artifact), CompilerProducts);
        }
        if (compilerReference is not null)
        {
            contract.RequireVersion(7, "Compiler references");
            RulesMSBuild.GraphCompilerReferences.Validate(node, Files.Resolve(compilerReference), CompilerProducts);
        }
        foreach (var dependency in declaration.ImplementationDependencies ?? [])
        {
            Files.Resolve(dependency);
            if (!node.ProjectReferences.Any(reference => Relative(reference) == dependency))
            {
                throw new InvalidDataException("Implementation dependency must be a direct ProjectReference: " + dependency);
            }
        }
        CompileGlobInputs.Validate(node.ProjectInstance, declaration, Files);
        var allowed = declaration.Inputs.Select(path => resolvedInputs[path]).ToHashSet(StringComparer.Ordinal);
        var sdkPrefix = Files.Sdk + Path.DirectorySeparatorChar;
        var projectDir = Path.GetDirectoryName(node.ProjectInstance.FullPath)!;
        Require(node.ProjectInstance.FullPath);
        foreach (var path in imports[node.ProjectInstance])
        {
            // SDK imports are covered by the SDK tree. NuGet-generated imports
            // must be explicitly declared just like authored props and targets.
            if (!path.StartsWith(sdkPrefix, StringComparison.Ordinal))
            {
                Require(path);
            }
        }
        foreach (var kind in MSBuildPolicy.TrackedFileItemKinds)
        {
            foreach (var item in node.ProjectInstance.GetItems(kind))
            {
                var path = Path.GetFullPath(item.EvaluatedInclude.Replace('\\', '/'), projectDir);
                if (!path.StartsWith(sdkPrefix, StringComparison.Ordinal) && File.Exists(path))
                {
                    Require(path);
                }
            }
        }
        var signingKey = node.ProjectInstance.GetPropertyValue("AssemblyOriginatorKeyFile");
        if (signingKey.Length != 0)
        {
            var path = Path.GetFullPath(signingKey.Replace('\\', '/'), projectDir);
            if (!path.StartsWith(sdkPrefix, StringComparison.Ordinal))
            {
                Require(path);
            }
        }
        var assets = node.ProjectInstance.GetPropertyValue("ProjectAssetsFile");
        if (assets.Length != 0)
        {
            var path = Path.GetFullPath(assets, projectDir);
            if (File.Exists(path))
            {
                Require(path);
            }
        }
        foreach (var path in allowed)
        {
            if (!File.Exists(path))
            {
                throw new InvalidDataException("Declared graph input is missing: " + path);
            }
        }
        void Require(string path)
        {
            if (!allowed.Contains(path) && !sharedPaths.Contains(path) && !helperOutputPaths.Contains(path))
            {
                if (RelativePathComponents.IsDirectoryBuildProbe(path))
                {
                    var authored = RelativePathComponents.AuthoredDirectoryBuildPath(path);
                    if (allowed.Contains(authored) || sharedPaths.Contains(authored))
                    {
                        return;
                    }
                }
                // Some SDK resolvers return Sdk/Sdk.props for archives containing
                // sdk/Sdk.props on case-insensitive filesystems. Require matching
                // bytes from the declared package; never accept a case-only match.
                if (IsVerifiedPackageAlias(path))
                {
                    return;
                }
                throw new InvalidDataException("Undeclared graph input for " + relative + ": " + RelativePathComponents.LogicalRelative(Files.Root, path));
            }
        }
    }

    private bool IsVerifiedPackageAlias(string path)
    {
        if (verifiedPackageAliases.TryGetValue(path, out var matched))
        {
            return matched;
        }
        matched = false;
        if (packagePathAliases.TryGetValue(path, out var aliases) && File.Exists(path))
        {
            var pathDigest = GetAliasDigest(path);
            matched = aliases.Any(alias => GetAliasDigest(alias) == pathDigest);
        }
        verifiedPackageAliases[path] = matched;
        return matched;
    }

    private string GetAliasDigest(string path)
    {
        if (!packageAliasDigests.TryGetValue(path, out var digest))
        {
            digest = ContractFiles.Digest(path);
            packageAliasDigests[path] = digest;
        }
        return digest;
    }

    public void Dispose() => collection.Dispose();
}
