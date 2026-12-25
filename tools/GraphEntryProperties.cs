namespace RulesMSBuild;

// Root overrides are explicit global properties, not inferred project settings.
// Restore drops TargetFramework only, retaining the authored package closure.
internal static class GraphEntryProperties
{
    internal static void Validate(IEnumerable<string> entries, Dictionary<string, Dictionary<string, string>> overrides, IEnumerable<string> tools)
    {
        var roots = entries.ToHashSet(StringComparer.Ordinal);
        var toolNames = tools.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (entry, values) in overrides)
        {
            if (!roots.Contains(entry) || values is null)
            {
                throw new InvalidDataException("Entry properties require a selected graph root: " + entry);
            }
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in values)
            {
                System.Xml.XmlConvert.VerifyNCName(name);
                if (!names.Add(name) || value is null || toolNames.Contains(name) ||
                    name.StartsWith("MSBuild", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Restore", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("_Bazel", StringComparison.OrdinalIgnoreCase) || name.Equals("PathMap", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("UseSharedCompilation", StringComparison.OrdinalIgnoreCase) || name.Equals("NetCoreSdkRoot", StringComparison.OrdinalIgnoreCase) || name.Equals("NETCoreSdkBundledVersionsProps", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("DOTNET_HOST_PATH", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("Reserved, ambiguous or conflicting graph entry property: " + name);
                }
            }
        }
    }

    // Native imports append a relative path to a layout root. Keep the marker
    // file in the contract and derive the root only after staging the layout.
    internal static string ToolValue(string name, string entry)
    {
        if (name.Equals("DesktopGraphHost", StringComparison.OrdinalIgnoreCase))
        {
            if (!entry.Replace('\\', '/').EndsWith("/MSBuild/Current/Bin/amd64/DesktopGraphHost.exe", StringComparison.Ordinal) ||
                !File.Exists(Path.Combine(Path.GetDirectoryName(entry)!, "MSBuild.exe")) || !File.Exists(entry + ".config"))
            {
                throw new InvalidDataException("DesktopGraphHost requires a declared x64 MSBuild layout and host configuration");
            }
            return entry;
        }
        if (name.Equals("IjwHostSourcePath", StringComparison.OrdinalIgnoreCase))
        {
            if (!Path.GetFileName(entry).Equals("ijwhost.dll", StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(entry) || !File.Exists(Path.Combine(Path.GetDirectoryName(entry)!, "ijwhost.lib")))
            {
                throw new InvalidDataException("IjwHostSourcePath requires a declared ijwhost.dll with ijwhost.lib alongside");
            }
            return entry;
        }
        var marker = name.ToUpperInvariant() switch
        {
            "PBTDIR" => "PresentationBuildTasks.dll",
            "VCTARGETSPATH" => "Microsoft.Cpp.Default.props",
            "VSINSTALLDIR" => "VC/Auxiliary/Build/Microsoft.VCToolsVersion.default.txt",
            "WINDOWSSDKDIR" or "WINDOWS10SDKPATH" or "UNIVERSALCRTSDKDIR" => "DesignTime/CommonConfiguration/Neutral/ucrt.props",
            _ => null,
        };
        if (marker is null)
        {
            return entry;
        }
        var path = Path.GetFullPath(entry);
        var suffix = Path.DirectorySeparatorChar + marker.Replace('/', Path.DirectorySeparatorChar);
        if (!path.EndsWith(suffix, StringComparison.Ordinal) || !File.Exists(path))
        {
            throw new InvalidDataException(name + " requires a declared " + marker + " entry");
        }
        var root = path[..^marker.Length];
        if (name.Equals("VSInstallDir", StringComparison.OrdinalIgnoreCase))
        {
            ValidateCompiler(root, path);
        }
        return root;
    }

    private static void ValidateCompiler(string root, string marker)
    {
        var value = File.ReadAllText(marker).Trim();
        if (!Version.TryParse(value, out var version) || version.Major != 14 || version.Build < 0 || version.Revision >= 0 ||
            version.ToString(3) != value)
        {
            throw new InvalidDataException("VSInstallDir requires an MSVC version in major.minor.build form in its declared marker");
        }
        // Minimum x64 C++/CLI layout checks, not a complete compiler dependency
        // inventory. The declared closure must carry every consumed tool file.
        string[] required = ["bin/Hostx64/x64/cl.exe", "bin/Hostx64/x64/link.exe", "bin/Hostx64/x64/c1xx.dll",
            "include/vcruntime.h", "include/vcclr.h", "lib/x64/msvcrt.lib", "lib/x64/msvcmrt.lib"];
        foreach (var file in required)
        {
            var relative = "VC/Tools/MSVC/" + value + "/" + file;
            if (!File.Exists(Path.Combine(root, relative)))
            {
                throw new InvalidDataException("VSInstallDir requires a declared x64 compiler file: " + relative);
            }
        }
    }

    internal static string Argument(string name, string value) => "-p:" + Assignment(name, value);

    internal static string Assignment(string name, string value) => name + "=" +
        Microsoft.Build.Evaluation.ProjectCollection.Escape(value).Replace(",", "%2C", StringComparison.Ordinal);

    internal static Dictionary<string, string> For(string entry, Dictionary<string, string> defaults, Dictionary<string, Dictionary<string, string>> overrides)
    {
        var properties = new Dictionary<string, string>(defaults, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in overrides.GetValueOrDefault(entry) ?? [])
        {
            properties[name] = value;
        }
        return properties;
    }
}
