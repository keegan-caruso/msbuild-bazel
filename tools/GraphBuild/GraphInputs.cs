using System.Collections.Concurrent;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.Build.Graph;

namespace RulesMSBuild.GraphBuild;

internal sealed class GraphInputs : IDisposable
{
    private readonly ProjectCollection collection;
    private readonly OutputOwnership<ProjectGraphNode> ownership;
    private readonly ConcurrentDictionary<ProjectInstance, string[]> imports = new(ReferenceEqualityComparer.Instance);
    private readonly GraphContract contract;
    private readonly InputDigestTracker digests;
    private readonly Dictionary<string, string> resolvedInputs;
    private readonly HashSet<string> sharedPaths;
    private readonly Dictionary<string, string> helperOutputs;
    private readonly Dictionary<ProjectGraphNode, ProjectContract> projects = [];
    private readonly Dictionary<ProjectGraphNode, string[]> nodeOutputDirectories = [];
    private readonly Dictionary<ProjectGraphNode, string[]> nodeDeclaredOutputFiles = [];
    private readonly Dictionary<ProjectGraphNode, string[]> nodeCompilerProducts = [];
    private readonly List<ProjectConfiguration> packaging = [];
    private readonly HashSet<string> declaredRestore;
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

    internal IEnumerable<IntermediateOutput> Intermediates(string target)
    {
        foreach (var node in Graph.ProjectNodes)
        {
            if (IsExternal(node))
            {
                continue;
            }
            var project = node.ProjectInstance;
            var projectRoot = Path.GetDirectoryName(project.FullPath)!;
            string? Relative(string name)
            {
                var value = project.GetPropertyValue(name);
                if (value.Length == 0)
                {
                    return null;
                }
                var full = Path.GetFullPath(value.Replace('\\', '/'), projectRoot);
                return RelativePathComponents.LogicalRelative(Files.Root, Path.TrimEndingDirectorySeparator(full));
            }

            var intermediate = Relative("IntermediateOutputPath");
            var publish = target == "Publish" ? Relative("PublishDir") : null;
            if (intermediate is null || intermediate == Relative("OutputPath") || intermediate == publish ||
                !For(node).OutputDirectories.Contains(intermediate, StringComparer.Ordinal))
            {
                continue;
            }
            var referenceFull = GraphProjectKind.ReferenceAssemblyPath(project);
            var reference = referenceFull is null
                ? null
                : RelativePathComponents.LogicalRelative(Files.Root, Path.TrimEndingDirectorySeparator(referenceFull));
            yield return new(intermediate, reference, publish);
        }
    }

    internal GraphInputs(GraphContract contract, GraphEvaluationOptions options)
    {
        var (root, sdkRoot, restored, _, debugSourceRoot, links, _, _) = options;
        Files = new(root, sdkRoot, links);
        helperOutputs = Files.ResolveInputs((contract.CppCliHelpers ?? []).Values.SelectMany(helper => helper.Outputs)
            .Where(path => File.Exists(Files.Resolve(path))));
        GraphTrees.Verify(contract, Files);
        contract = CompileGlobInputs.Expand(contract, Files);
        this.contract = contract;
        declaredRestore = (contract.Restore?.Outputs ?? []).ToHashSet(StringComparer.Ordinal);
        var resolvedShared = Files.ResolveInputs(contract.SharedInputs);
        sharedPaths = resolvedShared.Values.ToHashSet(StringComparer.Ordinal);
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
        collection = new ProjectCollection();
        Graph = GraphEvaluator.Evaluate(contract, Files, collection, imports, debugSourceRoot, links is not null);
        foreach (var node in Graph.ProjectNodes)
        {
            var declaration = Select(node, out var selected);
            if (selected?.PackOutputFiles is not null || selected?.PublishDirectory is not null)
            {
                packaging.Add(selected);
            }
            projects.Add(node, restored ? RestoreInputs(node, declaration) : declaration);
        }
        resolvedInputs = new Dictionary<string, string>(resolvedShared, StringComparer.Ordinal);
        var projectOnly = projects.Values.SelectMany(p => p.Inputs).Where(path => !resolvedShared.ContainsKey(path));
        foreach (var (relative, resolved) in Files.ResolveInputs(projectOnly))
        {
            resolvedInputs[relative] = resolved;
        }
        var outputPaths = Files.ResolveInputs(projects.Values.SelectMany(project => project.OutputDirectories.Concat(project.OutputFiles ?? [])), allowInputLinks: false);
        foreach (var node in Graph.ProjectNodes)
        {
            var declaration = For(node);
            nodeOutputDirectories[node] = declaration.OutputDirectories.Select(path => outputPaths[path]).ToArray();
            nodeDeclaredOutputFiles[node] = (declaration.OutputFiles ?? []).Select(path => outputPaths[path]).ToArray();
        }
        var validator = new GraphContractValidator(contract, Files, sharedPaths, helperOutputs.Values, resolvedInputs, Graph, CompilerProducts);
        foreach (var node in Graph.ProjectNodes)
        {
            validator.Validate(node, For(node), imports[node.ProjectInstance]);
        }
        ownership = new(Files.Root,
            Graph.ProjectNodes.SelectMany(node => nodeOutputDirectories[node].Select(path => (node, path))),
            Graph.ProjectNodes.SelectMany(node => nodeDeclaredOutputFiles[node].Select(path => (node, path))),
            resolvedInputs.Values);
        ownership.Validate();
        digests = new(Files, options, resolvedInputs.Concat(helperOutputs));
    }

    internal IEnumerable<string> SharedFiles => sharedPaths.Concat(helperOutputs.Values);
    internal IEnumerable<string> ProjectFiles(ProjectGraphNode node) => For(node).Inputs.Select(path => resolvedInputs[path]);

    internal bool IsExternal(ProjectGraphNode node) => contract.ExternalProjects?.ContainsKey(Relative(node)) == true;

    internal ProjectContract For(ProjectGraphNode node) => projects[node];

    private ProjectContract Select(ProjectGraphNode node, out ProjectConfiguration? selected)
    {
        selected = null;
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
        selected = matches[0];
        return project.SelectConfiguration(selected);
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
        var extensionRoot = Path.GetFullPath(extensions, directory);
        var generated = new[]
        {
            Path.GetFullPath(assets, directory),
            Path.Combine(extensionRoot, Path.GetFileName(instance.FullPath) + ".nuget.g.props"),
            Path.Combine(extensionRoot, Path.GetFileName(instance.FullPath) + ".nuget.g.targets"),
        };
        // Only a Restore declaration can make NuGet diagnostics graph inputs.
        var diagnostics = new[] { Path.GetFileName(instance.FullPath) + ".nuget.dgspec.json", "project.nuget.cache" }
            .Select(name => RelativePathComponents.LogicalRelative(Files.Root, Path.Combine(extensionRoot, name)))
            .Where(declaredRestore.Contains);
        var relative = generated.Select(path => RelativePathComponents.LogicalRelative(Files.Root, path)).Concat(diagnostics).ToArray();
        foreach (var path in relative)
        {
            if (!File.Exists(Files.Resolve(path)))
            {
                throw new InvalidDataException("Missing evaluated graph Restore output: " + path);
            }
        }
        var sharedImports = imports[instance].Select(path => RelativePathComponents.LogicalRelative(Files.Root, path))
            .Where(declaredRestore.Contains);
        return project with
        {
            Inputs = project.Inputs.Concat(relative).Concat(sharedImports).Distinct().ToArray()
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
        CompileGlobInputs.VerifyUnchanged(contract, Files);
        GraphTrees.Verify(contract, Files);
        GraphDirectories.Prepare(contract, Files, create: false);
        digests.Verify(Files);
    }

    public void Dispose() => collection.Dispose();
}
