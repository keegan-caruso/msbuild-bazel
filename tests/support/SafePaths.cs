internal sealed class TemporaryDirectory(string prefix = "") : IDisposable
{
    readonly DirectoryInfo directory = Directory.CreateTempSubdirectory(prefix);
    public string FullName => directory.FullName;
    public string Subdirectory(string name) => directory.CreateSubdirectory(name).FullName;
    public void Dispose()
    {
        try { directory.Delete(true); }
        catch (UnauthorizedAccessException) when (!OperatingSystem.IsWindows())
        {
            // Bazel materializes read-only output trees. Unlinking needs write access
            // to their directories, never to shared files or symlink destinations.
            var options = new EnumerationOptions
            {
                AttributesToSkip = FileAttributes.ReparsePoint,
                RecurseSubdirectories = true,
                IgnoreInaccessible = false,
            };
            foreach (var child in directory.EnumerateDirectories("*", options).Prepend(directory))
            {
                if ((child.UnixFileMode & UnixFileMode.UserWrite) == 0)
                    child.UnixFileMode |= UnixFileMode.UserWrite;
            }
            directory.Delete(true);
        }
    }
}

internal static class SafePaths
{
    internal static DriveInfo Drive(string path) => DriveInfo.GetDrives()
        .Where(d => path.StartsWith(d.Name, StringComparison.Ordinal) && (d.Name == "/" || Within(d.Name, path)))
        .MaxBy(d => d.Name.Length) ?? throw new IOException("No filesystem for " + path);

    internal static void RequireSpace(DriveInfo drive, int gib, string message, Action? trim = null)
    {
        long minimum = (long)gib << 30;
        if (trim != null && drive.AvailableFreeSpace < minimum)
        {
            trim();
            for (int i = 0; i < 5 && drive.AvailableFreeSpace < minimum; ++i) Thread.Sleep(1000);
        }
        Harness.Require(drive.AvailableFreeSpace >= minimum, message);
    }

    internal static string ReplaceAnchor(string text, string before, string after, bool unique = false)
    {
        int index = text.IndexOf(before, StringComparison.Ordinal);
        Harness.Require(index >= 0 && before.Length > 0 && before != after &&
            (!unique || text.LastIndexOf(before, StringComparison.Ordinal) == index), "Invalid edit anchor: " + before);
        return text[..index] + after + text[(index + before.Length)..];
    }

    internal static void EditFile(string path, string before, string after, bool all = false)
    {
        string text = File.ReadAllText(path);
        Harness.Require(text.Contains(before), "Missing edit anchor in " + path);
        File.WriteAllText(path, all ? text.Replace(before, after) : ReplaceAnchor(text, before, after));
    }

    static void LinkOrCopy(string source, string target)
    {
        try { File.CreateHardLink(target, source); }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException) { File.Copy(source, target); }
    }

    // Follow symlinked Bazel output directories before resolving relative tool links.
    internal static string Resolved(string path, int depth = 0)
    {
        Harness.Require(depth < 40, "Too many symbolic links at " + path);
        var full = GetFullPath(path);
        var current = GetPathRoot(full)!;
        foreach (var part in full[current.Length..].Split(DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Combine(current, part);
            current = File.ResolveLinkTarget(next, false) is { } target ? Resolved(target.FullName, depth + 1) : next;
        }
        Harness.Require(Path.Exists(current), current);
        return current;
    }

    // Resolve existing ancestors even when the requested output does not yet exist.
    internal static string Absolute(string path)
    {
        var full = GetFullPath(path);
        var current = GetPathRoot(full)!;
        foreach (var component in full[current.Length..].Split(DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Combine(current, component);
            if (Directory.Exists(current))
                current = Directory.ResolveLinkTarget(current, true)?.FullName ?? current;
            else if (File.Exists(current))
                current = File.ResolveLinkTarget(current, true)?.FullName ?? current;
        }
        return current;
    }
    internal static bool Within(string root, string path) => path == root || path.StartsWith(root + DirectorySeparatorChar, StringComparison.Ordinal);
    internal static void RequireFresh(string path, string message = "Use a fresh path: ") =>
        Harness.Require(!Path.Exists(path) && new FileInfo(path).LinkTarget == null, message + path);

    internal static string Fresh(string path)
    {
        RequireFresh(path, "Expected a new directory at ");
        return Directory.CreateDirectory(path).FullName;
    }

    internal static void CopyTree(string source, string target, Func<string, bool>? ignore = null,
        bool linkArchives = false, bool rejectDirectoryLinks = false)
    {
        Fresh(target);
        foreach (var path in Directory.EnumerateFileSystemEntries(source))
        {
            var name = GetFileName(path);
            if (ignore?.Invoke(name) == true) continue;
            string output = Combine(target, name);
            if (Directory.Exists(path))
            {
                Harness.Require(!rejectDirectoryLinks || new DirectoryInfo(path).LinkTarget == null, "Unexpected directory link: " + path);
                CopyTree(path, output, ignore, linkArchives, rejectDirectoryLinks);
            }
            else if (linkArchives && name == "source.tar") LinkOrCopy(path, output);
            else File.Copy(path, output);
        }
    }

    internal static void CopyWorkspace(string source, string destination, bool link = false, bool excludeBuildOutputs = false)
    {
        Directory.CreateDirectory(destination);
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            if (entry.Name.StartsWith("bazel-", StringComparison.Ordinal) || entry.Name == "MODULE.bazel.lock") continue;
            if (excludeBuildOutputs && entry is DirectoryInfo && entry.Name is "bin" or "obj") continue;
            var path = Combine(destination, entry.Name);
            if (entry is DirectoryInfo) CopyWorkspace(entry.FullName, path, link, excludeBuildOutputs);
            else if (link) LinkOrCopy(entry.FullName, path);
            else File.Copy(entry.FullName, path);
        }
    }
}
