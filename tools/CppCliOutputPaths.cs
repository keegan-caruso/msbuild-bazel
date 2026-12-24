namespace RulesMSBuild;

// Helper Restore may use a sibling directory selected by Directory.Build.props.
// Keep it below the helper's obj root and reject broad parent ownership.
internal static class CppCliOutputPaths
{
    internal static string[] Outputs(string project, string directory) => [project,
        Path.Combine(Path.GetDirectoryName(project)!, "packages.lock.json").Replace('\\', '/'),
        directory + "/project.assets.json",
        directory + "/" + Path.GetFileName(project) + ".nuget.g.props",
        directory + "/" + Path.GetFileName(project) + ".nuget.g.targets",
        directory + "/" + Path.GetFileName(project) + ".nuget.dgspec.json",
        directory + "/project.nuget.cache"];

    internal static bool IsReferenceCache(string project, string path) =>
        Path.GetFileName(path) == Path.GetFileNameWithoutExtension(project) + ".assets.cache" ||
        Path.GetFileName(path) == Path.GetFileName(project) + ".AssemblyReference.cache";

    internal static void ValidateReferenceCaches(string project, string directory, string[] paths)
    {
        if (paths.Length > 2 || paths.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length ||
            paths.Any(path => !RelativePathComponents.IsSafeRelative(path) || !path.StartsWith(directory + "/", StringComparison.Ordinal) ||
                !IsReferenceCache(project, path)))
        {
            throw new InvalidDataException("Invalid C++/CLI helper reference cache paths: " + project);
        }
    }

    internal static void ValidateAssetsDirectory(string project, string directory)
    {
        var parts = project.Split('/');
        var index = Array.LastIndexOf(parts, "obj");
        var root = string.Join('/', parts.Take(index + 1));
        var projectDirectory = Path.GetDirectoryName(project)!.Replace('\\', '/');
        if (!RelativePathComponents.IsSafeRelative(project) || !RelativePathComponents.IsSafeRelative(directory) ||
            index < 0 || !directory.StartsWith(root + "/", StringComparison.Ordinal) ||
            directory != projectDirectory && projectDirectory.StartsWith(directory + "/", StringComparison.Ordinal))
        {
            throw new InvalidDataException("C++/CLI helper assets require a dedicated directory below the helper obj root: " + directory);
        }
    }

    internal static bool Overlaps(string first, string second) =>
        first.Equals(second, StringComparison.OrdinalIgnoreCase) ||
        first.StartsWith(second + "/", StringComparison.OrdinalIgnoreCase) ||
        second.StartsWith(first + "/", StringComparison.OrdinalIgnoreCase);
}
