using Microsoft.Build.Graph;

namespace RulesMSBuild.GraphBuild;

internal sealed class GraphContractValidator(GraphContract contract, ContractFiles files, HashSet<string> sharedPaths,
    IEnumerable<string> helperOutputs, Dictionary<string, string> resolvedInputs, ProjectGraph graph,
    Func<ProjectGraphNode, IEnumerable<string>> compilerProducts)
{
    private readonly HashSet<string> helperOutputPaths = helperOutputs.ToHashSet(StringComparer.Ordinal);
    private readonly Dictionary<string, string[]> packagePathAliases = sharedPaths.Where(path => path.StartsWith(Path.Combine(files.Root, ".nuget") + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                .GroupBy(path => path, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> verifiedPackageAliases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> packageAliasDigests = new(StringComparer.Ordinal);
    private readonly Lazy<HashSet<ProjectGraphNode>> implementationReferenceNodes = new(() => GraphProjectKind.ImplementationReferenceNodes(graph));

    private string Relative(ProjectGraphNode node) => RelativePathComponents.LogicalRelative(files.Root, node.ProjectInstance.FullPath);

    internal void Validate(ProjectGraphNode node, ProjectContract declaration, string[] imports)
    {
        var relative = Relative(node);
        if (CppHelperBinding.IsNativeProject(relative) &&
            contract.CppCliHelpers?.ContainsKey(relative) != true &&
            CppHelperBinding.HasHelperTarget(node.ProjectInstance))
        {
            throw new InvalidDataException("Missing C++/CLI helper contract: " + relative);
        }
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
            if (contract.OwnedOnly && contract.ExternalProjects!.TryGetValue(producer, out var external) &&
                artifact == external.ReferenceInput && sharedPaths.Contains(files.Resolve(artifact)))
            {
                continue;
            }
            RulesMSBuild.GraphCompilerReferences.ValidateConsumer(node, files.ResolveInput(producer), files.Resolve(artifact), compilerProducts);
        }
        if (compilerReference is not null)
        {
            contract.RequireVersion(7, "Compiler references");
            RulesMSBuild.GraphCompilerReferences.Validate(node, files.Resolve(compilerReference), compilerProducts);
        }
        foreach (var dependency in declaration.ImplementationDependencies ?? [])
        {
            files.Resolve(dependency);
            if (!node.ProjectReferences.Any(reference => Relative(reference) == dependency))
            {
                throw new InvalidDataException("Implementation dependency must be a direct ProjectReference: " + dependency);
            }
        }
        CompileGlobInputs.Validate(node.ProjectInstance, declaration, files);
        var allowed = declaration.Inputs.Select(path => resolvedInputs[path]).ToHashSet(StringComparer.Ordinal);
        var sdkPrefix = files.Sdk + Path.DirectorySeparatorChar;
        var projectDir = Path.GetDirectoryName(node.ProjectInstance.FullPath)!;
        Require(node.ProjectInstance.FullPath);
        foreach (var path in imports)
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
                throw new InvalidDataException("Undeclared graph input for " + relative + ": " + RelativePathComponents.LogicalRelative(files.Root, path));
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
}
