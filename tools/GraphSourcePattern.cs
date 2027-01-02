namespace RulesMSBuild;

internal readonly record struct CompiledGraphSourcePattern(string Pattern, string Directory, string Prefix, bool Recursive)
{
    internal bool OverlapsDirectory(string path) =>
        Directory == path || Directory.StartsWith(path + "/", StringComparison.Ordinal) ||
        (Recursive && Matches(path + "/Output.cs"));

    internal bool Matches(string path)
    {
        var name = FileNameInScope(path);
        return !name.StartsWith('.') && name.EndsWith(".cs", StringComparison.Ordinal);
    }

    // Inventory validation also needs hidden files and package markers.
    internal ReadOnlySpan<char> FileNameInScope(string path)
    {
        if (!path.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return [];
        }
        var name = path.AsSpan(Prefix.Length);
        var lastSlash = name.LastIndexOf('/');
        if (lastSlash < 0)
        {
            return name;
        }
        if (!Recursive)
        {
            return [];
        }
        var dirs = name[..lastSlash];
        while (!dirs.IsEmpty)
        {
            var slash = dirs.IndexOf('/');
            var segment = slash < 0 ? dirs : dirs[..slash];
            if (GraphSourcePattern.ExcludedDirectory(segment))
            {
                return [];
            }
            dirs = slash < 0 ? ReadOnlySpan<char>.Empty : dirs[(slash + 1)..];
        }
        return name[(lastSlash + 1)..];
    }

    internal string[] Members(string root, bool checkPackages = false)
    {
        var pending = new Stack<string>();
        pending.Push(Path.Combine(root, Directory));
        var members = new List<string>();
        while (pending.TryPop(out var physical))
        {
            if (new DirectoryInfo(physical).LinkTarget is not null)
            {
                throw new InvalidDataException("Compile glob crosses a directory link: " + Pattern);
            }
            if (!System.IO.Directory.Exists(physical))
            {
                continue;
            }
            if (checkPackages && physical != root && (File.Exists(Path.Combine(physical, "BUILD")) || File.Exists(Path.Combine(physical, "BUILD.bazel"))))
            {
                throw new InvalidDataException("Compile glob crosses a Bazel package: " + Pattern);
            }
            members.AddRange(System.IO.Directory.EnumerateFiles(physical)
                .Where(path => path.EndsWith(".cs", StringComparison.Ordinal))
                .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')));
            if (Recursive)
            {
                foreach (var child in System.IO.Directory.EnumerateDirectories(physical).Where(path => !GraphSourcePattern.ExcludedDirectory(Path.GetFileName(path))))
                {
                    pending.Push(child);
                }
            }
        }
        return members.Order(StringComparer.Ordinal).ToArray();
    }
}

// Match Bazel's authored C# globs, excluding output and hidden directories.
internal static class GraphSourcePattern
{
    internal static CompiledGraphSourcePattern Compile(string pattern)
    {
        var recursive = Recursive(pattern);
        var parts = pattern.Split('/');
        var directoryParts = parts.Take(parts.Length - (recursive ? 2 : 1)).ToArray();
        if (parts[^1] != "*.cs" || directoryParts.Any(part => part is "" or "." or ".." || ExcludedDirectory(part) ||
            part.IndexOfAny(['*', '?', '[', ']', ':', '\\']) >= 0))
        {
            throw new InvalidDataException("Compile globs require workspace-relative directory/*.cs or directory/**/*.cs patterns: " + pattern);
        }
        var directory = string.Join('/', directoryParts);
        var prefix = directory.Length == 0 ? "" : directory + "/";
        return new CompiledGraphSourcePattern(pattern, directory, prefix, recursive);
    }

    internal static string Directory(string pattern) => Compile(pattern).Directory;

    internal static bool Recursive(string pattern) => pattern == "**/*.cs" || pattern.EndsWith("/**/*.cs", StringComparison.Ordinal);

    internal static bool ExcludedDirectory(string name) => ExcludedDirectory(name.AsSpan());

    internal static bool ExcludedDirectory(ReadOnlySpan<char> name) =>
        name.SequenceEqual("bin") || name.SequenceEqual("obj") || name.StartsWith('.') || name.StartsWith("bazel-", StringComparison.Ordinal);
}
