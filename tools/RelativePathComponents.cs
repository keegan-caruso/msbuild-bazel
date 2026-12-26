namespace RulesMSBuild;

// Logical paths use '/' on every host. Windows additionally aliases device
// names, alternate streams and trailing dots/spaces; reject those before IO.
// Filesystem containment and reparse-point checks remain the caller's job.
internal static class RelativePathComponents
{
    internal static StringComparer NativeComparer { get; } = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    internal static StringComparison NativeComparison { get; } = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static string? LogicalParent(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? null : path[..slash];
    }

    // MSBuild probes these names with fixed casing. On a case-insensitive
    // volume a default item can also name the same file as authored.
    internal static bool IsDirectoryBuildProbe(string path) =>
        Path.GetFileName(path.AsSpan()) is "Directory.Build.props" or "Directory.Build.targets";

    internal static string AuthoredDirectoryBuildPath(string file)
    {
        if (!File.Exists(file))
        {
            return file;
        }
        var name = Path.GetFileName(file);
        var matches = Directory.EnumerateFiles(Path.GetDirectoryName(file)!)
            .Where(candidate => name.Equals(Path.GetFileName(candidate), StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : file;
    }

    // Contract keys are logical paths; native full paths are used for filesystem IO.
    internal static string LogicalRelative(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return OperatingSystem.IsWindows() ? relative.Replace('\\', '/') : relative;
    }

    internal static bool IsSimpleAsciiName(string value) =>
        value.Length != 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    internal static bool IsSafeRelative(string path) => IsSafeRelative(path, OperatingSystem.IsWindows());

    internal static bool IsSafeRelative(string path, bool windows)
    {
        if (Path.IsPathRooted(path) || path.Contains('\\'))
        {
            return false;
        }
        var value = path.AsSpan();
        foreach (var range in value.Split('/'))
        {
            var component = value[range];
            if (component.IsEmpty || component.SequenceEqual(".") || component.SequenceEqual("..") ||
                windows && !IsWindowsComponent(component))
            {
                return false;
            }
        }
        return true;
    }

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
}
