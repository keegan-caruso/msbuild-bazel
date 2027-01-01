namespace RulesMSBuild.GraphBuild;

// Transfer the three SDK build inputs and any restored packages. Diagnostic
// files include machine-local hashes and are never consumed by these builds.
internal static class PartitionRestore
{
    internal static void Create(GraphContract contract, string root, string sdk, string output, bool singleNode, bool scopedRestore)
    {
        Validate(contract, scopedRestore);
        Restore.Run(contract, root, sdk, singleNode);
        var paths = new RestorePaths(root, sdk);
        if (contract.RestorePlan != RestoreAssets.ProjectOnly)
        {
            var files = LibraryAssets.PackageFiles(root).Order(StringComparer.Ordinal).ToArray();
            if (contract.RestorePlan == RestoreAssets.ManagedLibraries)
            {
                var selected = LibraryAssets.Select(contract.Projects.Keys, root, files)
                    ?? throw new InvalidDataException("Restore assets no longer match the managed library plan. Rerun sync.");
                files = files.Where(relative => LibraryAssets.Keep(relative, selected)).ToArray();
            }
            TransferPackages(files, root, output, paths.Capture);
        }
        foreach (var (local, portable) in ProjectAssets(contract, new(root, sdk), output))
        {
            paths.Capture(local, portable);
        }
    }

    internal static GraphContract Apply(GraphContract contract, string root, string sdk, string assets, InputLinks? links)
    {
        var scoped = contract.ExternalProjects is not null && contract.PartitionReferences is not null;
        Validate(contract, scoped);
        var paths = new RestorePaths(root, sdk);
        foreach (var (local, portable) in ProjectAssets(contract, new(root, sdk, links), assets))
        {
            paths.Apply(portable, local);
        }
        if (contract.RestorePlan == RestoreAssets.ProjectOnly)
        {
            return contract;
        }
        var packageRoot = Path.Combine(assets, ".nuget");
        // Standalone execution may see other groups' files. Read only owned package roots.
        var directories = scoped
            ? contract.Projects.Keys.Where(project => !contract.ExternalProjects!.ContainsKey(project))
                .SelectMany(project => NuGetLocks.PackagePaths(Path.Combine(root, project))).Distinct(StringComparer.Ordinal)
                .Select(path => Path.Combine(packageRoot, path))
            : Directory.Exists(packageRoot) ? [packageRoot] : Array.Empty<string>();
        var packages = directories.SelectMany(directory => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            .Select(file => RelativePathComponents.LogicalRelative(assets, file)).Order(StringComparer.Ordinal).ToArray();
        TransferPackages(packages, assets, root, paths.Apply, contract.RestorePlan == RestoreAssets.ManagedLibraries ? links : null);
        return contract with
        {
            SharedInputs = contract.SharedInputs.Concat(packages).ToArray()
        };
    }

    private static void Validate(GraphContract contract, bool scoped)
    {
        if (contract.GroupRestoreEligible == false)
        {
            throw new InvalidDataException("cache_restore is not supported for this synchronized graph. Set cache_restore = False to restore during Build.");
        }
        if (contract.RestorePlan == RestoreAssets.PackageStore && (scoped || contract.GroupRestoreEligible == true))
        {
            throw new InvalidDataException("Partitioned package builds require plain managed library assets. Use whole-graph Build.");
        }
        var eligible = contract.GroupRestoreEligible == true || contract.PackageDigests is { Length: > 0 }
            ? contract.DefinitionDigests is { Count: > 0 }
            : contract.StaticGraphRestoreEligible;
        if (!eligible || OperatingSystem.IsWindows() || contract.Restore is not null ||
            contract.EntryProperties?.Count > 0 || contract.ToolProperties?.Count > 0)
        {
            throw new InvalidDataException("Portable Restore requires synchronized SDK projects");
        }
    }

    private static void TransferPackages(string[] files, string source, string destination,
        Action<string, string> relocate, InputLinks? links = null)
    {
        foreach (var relative in files)
        {
            var file = Path.Combine(source, relative);
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (relative.Split('/') is [".nuget", _, _, ".nupkg.metadata"])
            {
                relocate(file, target);
            }
            else if (links is not null && ContractFiles.IsReadOnlyMode(file))
            {
                // ContractFiles rechecks these exact link targets and read-only modes after Build.
                File.CreateSymbolicLink(target, file);
                links.Add(relative, file);
            }
            else
            {
                File.Copy(file, target);
            }
        }
    }

    private static IEnumerable<(string Local, string Portable)> ProjectAssets(GraphContract contract, ContractFiles files, string assets)
    {
        foreach (var project in contract.Projects.Keys)
        {
            if (contract.OwnedOnly && contract.ExternalProjects!.ContainsKey(project))
            {
                continue;
            }
            var source = files.ResolveInput(project);
            var directory = Path.Combine(Path.GetDirectoryName(source)!, "obj");
            var name = Path.GetFileName(source);
            foreach (var file in new[] { "project.assets.json", name + ".nuget.g.props", name + ".nuget.g.targets" })
            {
                var local = Path.Combine(directory, file);
                yield return (local, Path.Combine(assets, Path.GetRelativePath(files.Root, local)));
            }
        }
    }
}
