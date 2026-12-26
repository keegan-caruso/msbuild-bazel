namespace RulesMSBuild;

internal static class PathResolution
{
    internal static string RealPath(string path) => RealPath(path, 0);

    private static string RealPath(string path, int depth)
    {
        if (depth > 64)
        {
            throw new IOException("Too many symbolic links while resolving: " + path);
        }
        path = Path.GetFullPath(path);
        var current = Path.GetPathRoot(path)!;
        foreach (var component in path[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, component);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.LinkTarget is not null)
            {
                // A link target can itself contain links in ancestor components.
                // Resolve that complete path before continuing with the suffix.
                var target = info.ResolveLinkTarget(returnFinalTarget: false) ?? throw new IOException("Broken link: " + current);
                current = RealPath(target.FullName, depth + 1);
            }
        }
        return current;
    }
}
