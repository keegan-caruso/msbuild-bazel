namespace RulesMSBuild.ProjectSync;

// All paths are relative to the authored workspace. Prepared Sync must only
// inspect the declared list, even when other files are visible to the process.
internal interface ISourceInventory
{
    string[] Members(CompiledGraphSourcePattern pattern);
    bool IsPackageOrLink(string directory);
    bool IsAuthoredLink(string path);

    bool HasPackageOrLink(string directory, HashSet<string> verified)
    {
        var prefix = "";
        foreach (var part in directory.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            prefix = prefix.Length == 0 ? part : prefix + "/" + part;
            if (verified.Contains(prefix))
            {
                continue;
            }
            if (IsPackageOrLink(prefix))
            {
                return true;
            }
            verified.Add(prefix);
        }
        return false;
    }

    // Bazel's compound *.cs pattern does not match dot-prefixed files.
    bool IsUnsafeMember(string path) => Path.GetFileName(path).StartsWith('.') || IsAuthoredLink(path);
}

internal sealed class WorkspaceSourceInventory(string root) : ISourceInventory
{
    public string[] Members(CompiledGraphSourcePattern pattern) => pattern.Members(root, checkPackages: true);

    public bool IsPackageOrLink(string directory)
    {
        var path = Path.Combine(root, directory);
        return new FileInfo(path).LinkTarget is not null ||
            (OperatingSystem.IsWindows() && new DirectoryInfo(path).LinkTarget is not null) ||
            File.Exists(Path.Combine(path, "BUILD")) || File.Exists(Path.Combine(path, "BUILD.bazel"));
    }

    public bool IsAuthoredLink(string path) =>
        (File.GetAttributes(Path.Combine(root, path)) & FileAttributes.ReparsePoint) != 0;
}

internal sealed class DeclaredSourceInventory(IReadOnlySet<string> sources) : ISourceInventory
{
    private readonly IReadOnlySet<string> paths = sources;

    // Compaction queries one directory per compiler source group.
    private readonly Lazy<Dictionary<string, string[]>> byDirectory = new(() => sources
        .Where(path => path.EndsWith(".cs", StringComparison.Ordinal))
        .GroupBy(path => Path.GetDirectoryName(path)!.Replace('\\', '/'), StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.Order(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal));

    public bool IsPackageOrLink(string directory) =>
        paths.Contains(directory + "/BUILD") || paths.Contains(directory + "/BUILD.bazel");

    // Bazel stages declared sources as input links.
    public bool IsAuthoredLink(string path) => false;

    public string[] Members(CompiledGraphSourcePattern pattern)
    {
        if (!pattern.Recursive)
        {
            return byDirectory.Value.GetValueOrDefault(pattern.Directory) ?? [];
        }
        var members = new List<string>();
        foreach (var path in paths)
        {
            var name = pattern.FileNameInScope(path);
            if ((name.SequenceEqual("BUILD") || name.SequenceEqual("BUILD.bazel")) && name.Length != path.Length)
            {
                throw new InvalidDataException("Compile glob crosses a Bazel package: " + pattern.Pattern);
            }
            if (name.EndsWith(".cs", StringComparison.Ordinal))
            {
                members.Add(path);
            }
        }
        members.Sort(StringComparer.Ordinal);
        return members.ToArray();
    }
}
