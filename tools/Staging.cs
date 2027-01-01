namespace RulesMSBuild;

internal sealed class Scratch : IDisposable
{
    internal string Root
    {
        get;
        private set;
    }

    internal Scratch(string? output = null, string? prefix = null)
    {
        Root = string.IsNullOrEmpty(output)
            ? Directory.CreateTempSubdirectory(prefix ?? "msbuild-").FullName
            : Directory.CreateDirectory(Path.Combine(output, (prefix ?? ".stage.") + Path.GetRandomFileName())).FullName;
    }

    internal static Scratch ForAction(string output, string name)
    {
        // Claim the fixed path atomically. Never clean up an existing directory.
        var scratch = new Scratch(output);
        try
        {
            var path = Path.Combine(output, name);
            Directory.Move(scratch.Root, path);
            scratch.Root = path;
            return scratch;
        }
        catch
        {
            scratch.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        // Never clear flags through a link.
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        if (OperatingSystem.IsWindows())
        {
            // Bazel may provide read-only files.
            foreach (var path in Directory.EnumerateFiles(Root, "*", options))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
                }
            }
        }
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (UnauthorizedAccessException) when (!OperatingSystem.IsWindows())
        {
            // POSIX unlink requires write access to the parent directory.
            // Only retry on failure, leaving files (including hardlinks) alone.
            foreach (var path in Directory.EnumerateDirectories(Root, "*", options).Prepend(Root))
            {
                var mode = File.GetUnixFileMode(path);
                if ((mode & UnixFileMode.UserWrite) == 0)
                {
                    File.SetUnixFileMode(path, mode | UnixFileMode.UserWrite);
                }
            }
            Directory.Delete(Root, recursive: true);
        }
    }
}

internal static class Staging
{
    internal static string Safe(string value)
    {
        if (string.IsNullOrEmpty(value) || !RelativePathComponents.IsSafeRelative(value) || value.IndexOfAny(['\0', '\r', '\n']) >= 0)
        {
            throw new InvalidDataException("Unsafe logical path: " + value);
        }

        return value;
    }

    internal static string Under(string root, string relative) => Path.Combine(root, Safe(relative));

    internal static int Metadata(string tree, string index, string expected, string entry, string output, string[] names)
    {
        if (index.Length != 0 && File.ReadAllText(index).TrimEnd('\n') != expected ||
            Directory.EnumerateFileSystemEntries(tree).Count() != names.Length ||
            names.Any(name => !File.Exists(Under(tree, name))))
        {
            throw new InvalidDataException("Dynamic runtime layout requires native_runfiles = False");
        }
        Directory.CreateDirectory(output);
        File.Copy(entry, Path.Combine(output, Path.GetFileName(entry)));
        foreach (var name in names)
        {
            File.Copy(Under(tree, name), Under(output, name));
        }
        return 0;
    }

    internal static int Runtime(string manifest)
    {
        using var reader = File.OpenText(manifest);
        var prefix = (reader.ReadLine() ?? throw new InvalidDataException("Missing SDK root")) + "/";
        var output = reader.ReadLine() ?? throw new InvalidDataException("Missing runtime output");
        Directory.CreateDirectory(output);
        while (reader.ReadLine() is { } file)
        {
            if (!file.StartsWith(prefix, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Runtime input outside SDK: " + file);
            }
            var target = Under(output, file[prefix.Length..]);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        return 0;
    }

    internal static void Input(string source, string workspace, string relative)
    {
        var destination = Under(workspace, relative);
        if (Path.Exists(destination))
        {
            throw new InvalidDataException("Duplicate staged input: " + relative);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (source.Length == 0)
        {
            using var placeholder = File.Open(destination, FileMode.CreateNew, FileAccess.Write);
        }
        else if (Directory.Exists(source))
        {
            CopyDirectory(source, destination, []);
        }
        else
        {
            File.Copy(source, destination);
        }
    }

    // Follow sandbox links into declared trees, but never publish links back to inputs.
    internal static void CopyDirectory(string source, string output, HashSet<string> ancestors)
    {
        var directory = new DirectoryInfo(source);
        var physical = directory.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? directory.FullName;
        if (!ancestors.Add(physical))
        {
            throw new InvalidDataException("Cyclic directory link: " + source);
        }
        Directory.CreateDirectory(output);
        foreach (var file in Directory.EnumerateFileSystemEntries(physical))
        {
            var target = Path.Combine(output, Path.GetFileName(file));
            if (Directory.Exists(file))
            {
                CopyDirectory(file, target, ancestors);
            }
            else
            {
                File.Copy(file, target);
            }
        }
        ancestors.Remove(physical);
    }
}
