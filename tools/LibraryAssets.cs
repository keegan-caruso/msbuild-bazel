namespace RulesMSBuild;

// Use NuGet's resolved targets, including transitive dependencies and every
// project in the graph. Keep whole selected folders for XML docs and symbols.
internal static class LibraryAssets
{
    internal static IEnumerable<string> PackageFiles(string root)
    {
        var packages = Path.Combine(root, ".nuget");
        return Directory.Exists(packages)
            ? Directory.EnumerateFiles(packages, "*", SearchOption.AllDirectories)
                .Select(file => RelativePathComponents.LogicalRelative(root, file))
            : [];
    }

    internal static HashSet<string>? Select(
        IEnumerable<string> projects,
        string root,
        IEnumerable<string> files,
        ProjectAssetsCache? cache = null)
    {
        if (!files.All(IsLibraryFile))
        {
            return null;
        }
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in projects)
        {
            var directory = Path.Combine(root, Path.GetDirectoryName(project)!, "obj");
            // GeneratePathProperty exposes the entire package to authored items.
            var props = Path.Combine(directory, Path.GetFileName(project) + ".nuget.g.props");
            if (File.ReadAllText(props).Contains("<Pkg", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            var assetsPath = Path.Combine(directory, "project.assets.json");
            var summary = cache is not null ? cache.Get(assetsPath) : ProjectAssetsSummary.Read(assetsPath);
            if (summary.LibraryAssetFolders is null)
            {
                return null;
            }
            selected.UnionWith(summary.LibraryAssetFolders);
        }
        return selected.Count == 0 ? null : selected;
    }

    private static bool IsLibraryFile(string path) => path.Split('/') switch
    {
        [".nuget", _, _, var name] => name is ".nupkg.metadata" or ".signature.p7s" ||
            Path.GetExtension(name).ToLowerInvariant() is ".nupkg" or ".sha512" or ".nuspec" or ".txt" or ".md" or ".png",
        [".nuget", _, _, "lib" or "ref", _, var name] => name == "_._" ||
            Path.GetExtension(name).ToLowerInvariant() is ".dll" or ".xml" or ".pdb",
        _ => false,
    };

    internal static bool Keep(string path, HashSet<string> selected) =>
        path.Split('/') is [".nuget", _, _, "lib" or "ref", _, _]
            ? selected.Contains(Path.GetDirectoryName(path)!.Replace('\\', '/'))
            : !path.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase);
}
