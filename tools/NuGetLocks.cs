using System.Collections.Concurrent;
using System.Text.Json;

namespace RulesMSBuild;

// Parsed summary of one project.assets.json file, shared across evaluation,
// library-asset projection, and partition package extraction within one run.
internal sealed class ProjectAssetsSummary
{
    internal string[] PackageLibraryNames
    {
        get;
    }
    internal string[]? LibraryAssetFolders
    {
        get;
    }
    private readonly string[] packagePaths;
    private readonly string? invalidPackageName;

    private ProjectAssetsSummary(
        string[] packageLibraryNames,
        string[] packagePaths,
        string? invalidPackageName,
        string[]? libraryAssetFolders)
    {
        PackageLibraryNames = packageLibraryNames;
        this.packagePaths = packagePaths;
        this.invalidPackageName = invalidPackageName;
        LibraryAssetFolders = libraryAssetFolders;
    }

    internal string[] GetValidatedPackagePaths()
    {
        if (invalidPackageName is not null)
        {
            throw new InvalidDataException("Invalid resolved package path: " + invalidPackageName);
        }
        return packagePaths;
    }

    internal bool HasLockedPackage(string id, HashSet<string> identities)
    {
        foreach (var name in PackageLibraryNames)
        {
            if (name.StartsWith(id + "/", StringComparison.OrdinalIgnoreCase) && identities.Contains(name))
            {
                return true;
            }
        }
        return false;
    }

    internal static ProjectAssetsSummary Read(string assetsPath)
    {
        using var stream = File.OpenRead(assetsPath);
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        var libraries = root.GetProperty("libraries");

        var names = new List<string>();
        var paths = new List<string>();
        string? invalidName = null;
        foreach (var item in libraries.EnumerateObject())
        {
            if (item.Value.GetProperty("type").GetString() != "package")
            {
                continue;
            }
            names.Add(item.Name);
            if (invalidName is null)
            {
                if (item.Value.TryGetProperty("path", out var pathProp) && pathProp.GetString() is { } path &&
                    RelativePathComponents.IsSafeRelative(path) && path.Split('/').Length == 2)
                {
                    paths.Add(path);
                }
                else
                {
                    invalidName = item.Name;
                }
            }
        }

        string[]? libraryFolders = null;
        if (root.TryGetProperty("version", out var versionProp) && versionProp.GetInt32() is 3 or 4 &&
            root.TryGetProperty("targets", out var targets))
        {
            var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var valid = true;
            foreach (var target in targets.EnumerateObject())
            {
                foreach (var item in target.Value.EnumerateObject())
                {
                    if (item.Value.GetProperty("type").GetString() == "package" && !AddLibraryFolders(item, libraries, selected))
                    {
                        valid = false;
                        break;
                    }
                }
                if (!valid)
                {
                    break;
                }
            }
            if (valid)
            {
                libraryFolders = selected.ToArray();
            }
        }

        return new ProjectAssetsSummary(
            names.ToArray(),
            invalidName is null ? paths.Order(StringComparer.Ordinal).ToArray() : [],
            invalidName,
            libraryFolders);
    }

    private static bool AddLibraryFolders(JsonProperty item, JsonElement libraries, HashSet<string> selected)
    {
        if (!libraries.TryGetProperty(item.Name, out var library) ||
            !library.TryGetProperty("path", out var path) || path.GetString() is not { } package)
        {
            return false;
        }
        foreach (var group in item.Value.EnumerateObject())
        {
            if (group.Name is "type" or "dependencies" or "frameworkAssemblies" or "frameworkReferences")
            {
                continue;
            }
            if (group.Name is not ("compile" or "runtime"))
            {
                return false;
            }
            foreach (var asset in group.Value.EnumerateObject())
            {
                if (asset.Name.Split('/') is not ["lib" or "ref", _, _])
                {
                    return false;
                }
                selected.Add(".nuget/" + package + "/" + Path.GetDirectoryName(asset.Name)!.Replace('\\', '/'));
            }
        }
        return true;
    }
}

internal sealed class ProjectAssetsCache
{
    private readonly ConcurrentDictionary<string, ProjectAssetsSummary> summaries = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal ProjectAssetsSummary Get(string assetsPath) =>
        summaries.GetOrAdd(Path.GetFullPath(assetsPath), ProjectAssetsSummary.Read);
}

// Match NuGet's native precedence: existing project-specific lock, then default.
internal static class NuGetLocks
{
    internal static string Named(string project) => Path.Combine(Path.GetDirectoryName(project)!,
        "packages." + Path.GetFileNameWithoutExtension(project).Replace(' ', '_') + ".lock.json");

    internal static string ForProject(string project) => File.Exists(Named(project)) ? Named(project) :
        Path.Combine(Path.GetDirectoryName(project)!, "packages.lock.json");

    internal static bool IsLockFile(string path) => Path.GetFileName(path) == "packages.lock.json" ||
        Path.GetFileName(path).StartsWith("packages.", StringComparison.Ordinal) && path.EndsWith(".lock.json", StringComparison.Ordinal);

    // NuGet's resolved libraries include indirect packages and exclude
    // unrelated members of a repository-wide inventory.
    internal static string[] PackagePaths(string project, ProjectAssetsCache? cache = null)
    {
        var assetsPath = Path.Combine(Path.GetDirectoryName(project)!, "obj", "project.assets.json");
        var summary = cache is not null ? cache.Get(assetsPath) : ProjectAssetsSummary.Read(assetsPath);
        return summary.GetValidatedPackagePaths();
    }

    // Seed only in the owned updater copy. NuGet fills these blank native locks;
    // publication includes only projects reached by Restore, never unused seeds.
    internal static List<string> SeedSharedDirectories(string root)
    {
        var seeds = new List<string>();
        var projects = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => Path.GetExtension(path) is ".csproj" or ".vbproj" or ".fsproj" or ".ilproj" or ".proj");
        foreach (var group in projects.GroupBy(Path.GetDirectoryName).Where(group => group.Count() > 1))
        {
            var paths = group.Select(Named).Distinct(StringComparer.Ordinal).ToArray();
            foreach (var path in paths.Where(path => !File.Exists(path)))
            {
                File.WriteAllText(path, "");
                seeds.Add(path);
            }
        }
        return seeds;
    }
}
