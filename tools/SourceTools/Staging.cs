namespace RulesMSBuild.SourceTools;

internal static class Staging
{
    internal static string Safe(string path)
    {
        if (Path.IsPathRooted(path) || path.IndexOfAny(['\\', '\0', '\r', '\n']) >= 0)
        {
            throw new InvalidDataException("Unsafe logical path: " + path);
        }
        var value = path.AsSpan();
        foreach (var range in value.Split('/'))
        {
            var component = value[range];
            if (component is "" or "." or ".." || OperatingSystem.IsWindows() && !IsWindowsComponent(component))
            {
                throw new InvalidDataException("Unsafe logical path: " + path);
            }
        }
        return path;
    }

    internal static string Under(string root, string relative) => Path.Combine(root, Safe(relative));

    private static bool IsWindowsComponent(ReadOnlySpan<char> component)
    {
        if (component[^1] is '.' or ' ' || component.IndexOfAny("<>:\"|?*") >= 0)
        {
            return false;
        }
        foreach (var character in component)
        {
            if (character < ' ')
            {
                return false;
            }
        }
        var dot = component.IndexOf('.');
        var name = (dot < 0 ? component : component[..dot]).TrimEnd(' ');
        if (name.Equals("CON", StringComparison.OrdinalIgnoreCase) || name.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("AUX", StringComparison.OrdinalIgnoreCase) || name.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) || name.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return name.Length != 4 ||
            !(name[..3].Equals("COM", StringComparison.OrdinalIgnoreCase) || name[..3].Equals("LPT", StringComparison.OrdinalIgnoreCase)) ||
            name[3] is not (>= '1' and <= '9' or '\u00b9' or '\u00b2' or '\u00b3');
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

internal sealed class NativeScratch : IDisposable
{
    internal string Root { get; } = Directory.CreateTempSubdirectory("runtime-native-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (UnauthorizedAccessException) when (!OperatingSystem.IsWindows())
        {
            // Restore write permission only on extracted directories, never on links.
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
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
