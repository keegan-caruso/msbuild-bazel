using System.Collections.Concurrent;
using Microsoft.Build.Graph;

namespace RulesMSBuild.GraphBuild;

// Output ownership and compiler boundaries apply even without an MSBuild cache.
internal sealed class GraphVerification(GraphInputs inputs, TemporaryOutputs temporaryOutputs)
{
    private readonly Dictionary<ProjectGraphNode, string[]> outputDirectories = inputs.Graph.ProjectNodes.ToDictionary(node => node, node => inputs.OutputDirectories(node).ToArray());
    private readonly ConcurrentDictionary<ProjectGraphNode, HashSet<ProjectGraphNode>> dependencies = new();
    private readonly ConcurrentDictionary<ProjectGraphNode, HashSet<string>> dependencyCopyNames = new();
    private readonly ConcurrentDictionary<ProjectGraphNode, string> configuredKeys = new();
    private readonly ConcurrentDictionary<string, Lazy<string>> outputDigests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> relativeOutputDigests = new(StringComparer.Ordinal);

    internal IReadOnlyDictionary<string, string> VerifiedRelativeDigests => relativeOutputDigests;

    internal void VerifyFreshBuild(GraphBuildResult result)
    {
        foreach (var (node, build) in result.ResultsByNode)
        {
            if (inputs.IsExternal(node))
            {
                continue;
            }
            inputs.VerifyCompilerReferences(node, build.ProjectStateAfterBuild);
            VerifyNode(node);
        }
    }

    internal void VerifyNode(ProjectGraphNode node)
    {
        VerifyDependencies(node);
        VerifyOutputs(node);
    }

    private void VerifyOutputs(ProjectGraphNode node)
    {
        foreach (var file in inputs.DeclaredOutputFiles(node))
        {
            if (!File.Exists(file))
            {
                throw new InvalidDataException("Missing declared output file: " + file);
            }
        }
        var products = inputs.Files.ResolveInputs(ProductPaths(node), allowInputLinks: false);
        foreach (var (relative, file) in products)
        {
            ValidateCopyOwnership(node, relative);
            var producer = (inputs.For(node).DependencyCopies ?? []).GetValueOrDefault(relative);
            if (producer is not null)
            {
                var source = inputs.Files.ResolveInput(producer);
                var immutable = inputs.IsDeclaredCopyInput(source);
                var sourceDigest = OutputDigest(source);
                var copyDigest = OutputDigest(file);
                if ((!IsDependencyOutput(node, source) && !immutable) || sourceDigest != copyDigest)
                {
                    throw new InvalidDataException("Declared dependency copy does not match its producer: " + relative);
                }
                relativeOutputDigests[producer] = sourceDigest;
                relativeOutputDigests[relative] = copyDigest;
            }
        }
    }

    private void VerifyDependencies(ProjectGraphNode node)
    {
        // SDK compilation can see transitive reference assemblies. A grandchild
        // API change must invalidate those consumers even if its parent API stays put.
        if (inputs.For(node).CompilerReferencesComplete)
        {
            foreach (var (producer, artifact) in (inputs.For(node).CompilerReferences ?? []).OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                var declared = inputs.Files.Resolve(artifact);
                if (!File.Exists(declared))
                {
                    throw new InvalidDataException("Missing declared consumer compiler reference: " + artifact);
                }
            }
        }
        IEnumerable<ProjectGraphNode> references = inputs.For(node).ReferenceBoundary &&
            !node.ProjectInstance.GetPropertyValue("DisableTransitiveProjectReferences").Equals("true", StringComparison.OrdinalIgnoreCase)
            ? DependencyNodes(node) : node.ProjectReferences;
        // Outer nodes and traversal coordinators have no assembly. NoTargets
        // producers keep their own artifact edge instead of a compiler boundary.
        if (inputs.For(node).ReferenceBoundary)
        {
            references = references.SelectMany(reference => !GraphProjectKind.HasAssembly(reference.ProjectInstance) && !GraphProjectKind.IsNoTargets(reference.ProjectInstance)
                ? DependencyNodes(reference).Where(dependency => GraphProjectKind.HasAssembly(dependency.ProjectInstance) || GraphProjectKind.IsNoTargets(dependency.ProjectInstance))
                : new[] { reference }).Distinct();
        }
        foreach (var reference in references.OrderBy(ConfiguredKey, StringComparer.Ordinal))
        {
            var authored = node.ProjectInstance.GetItems("ProjectReference").Where(item =>
                Path.GetFullPath(item.EvaluatedInclude.Replace('\\', '/'), Path.GetDirectoryName(node.ProjectInstance.FullPath)!) == reference.ProjectInstance.FullPath);
            var implementation = GraphProjectKind.IsNoTargets(reference.ProjectInstance) || !inputs.For(node).ReferenceBoundary || (inputs.For(node).ImplementationDependencies ?? []).Contains(inputs.Relative(reference), StringComparer.Ordinal) || authored.Any(item => item.GetMetadataValue("OutputItemType").Length != 0 ||
                item.GetMetadataValue("ReferenceOutputAssembly").Equals("false", StringComparison.OrdinalIgnoreCase) ||
                item.GetMetadataValue("Targets").Length != 0);
            if (!implementation)
            {
                // Complete reviewed inventories exclude unselected compiler edges.
                if (inputs.For(node).CompilerReferencesComplete)
                {
                    continue;
                }
                var project = reference.ProjectInstance;
                var declaration = (inputs.For(node).CompilerReferences ?? []).GetValueOrDefault(inputs.Relative(reference)) ?? inputs.For(reference).CompilerReference;
                if (declaration is not null)
                {
                    var declared = inputs.Files.Resolve(declaration);
                    if (!File.Exists(declared))
                    {
                        throw new InvalidDataException("Missing declared compiler reference: " + declaration);
                    }
                    continue;
                }
                var path = GraphProjectKind.ReferenceAssemblyPath(project);
                if (path is null || !File.Exists(path))
                {
                    path = TargetPath(reference);
                }
                if (!File.Exists(path))
                {
                    throw new InvalidDataException("Missing dependency result: " + path);
                }
            }
        }
    }

    private string ConfiguredKey(ProjectGraphNode node) =>
        configuredKeys.GetOrAdd(node, static current => ConfiguredProjectKey.Create(current.ProjectInstance));

    private void ValidateCopyOwnership(ProjectGraphNode node, string relative)
    {
        if (!inputs.For(node).ReferenceBoundary || (inputs.For(node).DependencyCopies ?? []).ContainsKey(relative))
        {
            return;
        }
        var name = Path.GetFileName(relative);
        var target = Path.GetFileName(TargetPath(node));
        if (name == target || name == Path.ChangeExtension(target, ".pdb") || name == Path.ChangeExtension(target, ".xml"))
        {
            return;
        }
        var names = dependencyCopyNames.GetOrAdd(node, current => DependencyNodes(current)
            .Where(dependency => GraphProjectKind.HasAssembly(dependency.ProjectInstance))
            .SelectMany(dependency => new[] { Path.GetFileName(TargetPath(dependency)), Path.ChangeExtension(Path.GetFileName(TargetPath(dependency)), ".pdb"), Path.ChangeExtension(Path.GetFileName(TargetPath(dependency)), ".xml") })
            .ToHashSet(StringComparer.Ordinal));
        if (names.Contains(name))
        {
            throw new InvalidDataException("Undeclared dependency copy at reviewed reference boundary: " + relative);
        }
    }

    private string OutputDigest(string path) => outputDigests.GetOrAdd(path, file => new Lazy<string>(() => ContractFiles.Digest(file))).Value;

    private bool IsDependencyOutput(ProjectGraphNode node, string path) => File.Exists(path) &&
        inputs.OutputOwner(path) is { } owner && DependencyNodes(node).Contains(owner);

    private IEnumerable<string> ProductPaths(ProjectGraphNode current)
    {
        var resourceState = ResourceState(current);
        return outputDirectories[current]
            .Where(Directory.Exists).SelectMany(dir => Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            // SDK resource state records source timestamps and is optional. Recreate
            // it on a miss rather than publishing machine-specific dependency state.
            .Where(path => !path.EndsWith(".AssemblyReference.cache", StringComparison.Ordinal) && path != resourceState)
            .Concat(inputs.DeclaredOutputFiles(current).Where(File.Exists))
            // Task scratch is not a dependency product, even while its producer
            // has finished and cleanup is waiting for the complete graph.
            .Where(path => !temporaryOutputs.Contains(path))
            .Select(path => RelativePathComponents.LogicalRelative(inputs.Files.Root, path));
    }

    private static string ResourceState(ProjectGraphNode node) => Path.GetFullPath(
        Path.Combine(node.ProjectInstance.GetPropertyValue("IntermediateOutputPath").Replace('\\', Path.DirectorySeparatorChar), Path.GetFileName(node.ProjectInstance.FullPath) + ".GenerateResource.cache"),
        Path.GetDirectoryName(node.ProjectInstance.FullPath)!);

    private HashSet<ProjectGraphNode> DependencyNodes(ProjectGraphNode node) => dependencies.GetOrAdd(node, current =>
    {
        var visited = new HashSet<ProjectGraphNode>();
        var pending = new Stack<ProjectGraphNode>(current.ProjectReferences);
        while (pending.TryPop(out var dependency))
        {
            if (visited.Add(dependency))
            {
                foreach (var child in dependency.ProjectReferences)
                {
                    pending.Push(child);
                }
            }
        }
        return visited;
    });

    private static string TargetPath(ProjectGraphNode node) => Path.GetFullPath(node.ProjectInstance.GetPropertyValue("TargetPath"), Path.GetDirectoryName(node.ProjectInstance.FullPath)!);
}
