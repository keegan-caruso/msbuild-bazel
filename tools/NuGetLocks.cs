using System.Text.Json;

namespace RulesMSBuild;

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
    internal static string[] PackagePaths(string project)
    {
        using var stream = File.OpenRead(Path.Combine(Path.GetDirectoryName(project)!, "obj", "project.assets.json"));
        using var assets = JsonDocument.Parse(stream);
        return assets.RootElement.GetProperty("libraries").EnumerateObject()
            .Where(item => item.Value.GetProperty("type").GetString() == "package")
            .Select(item => item.Value.GetProperty("path").GetString() is { } path &&
                RelativePathComponents.IsSafeRelative(path) && path.Split('/').Length == 2
                    ? path : throw new InvalidDataException("Invalid resolved package path: " + item.Name))
            .Order(StringComparer.Ordinal).ToArray();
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
