namespace RulesMSBuild;

internal static class IsolatedDotnet
{
    private static readonly (string Name, string Value)[] CanonicalVariables =
    [
        ("DOTNET_ADD_GLOBAL_TOOLS_TO_PATH", "false"),
        ("DOTNET_CLI_TELEMETRY_OPTOUT", "1"),
        ("DOTNET_CLI_USE_MSBUILD_SERVER", "false"),
        ("DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE", "true"),
        ("DOTNET_GENERATE_ASPNET_CERTIFICATE", "false"),
        ("DOTNET_NOLOGO", "1"),
        ("DOTNET_SKIP_FIRST_TIME_EXPERIENCE", "1"),
        ("MSBUILDDISABLENODEREUSE", "1"),
        ("MSBUILDUSESERVER", "0"),
    ];

    internal static IReadOnlyList<(string Name, string Value)> Canonical => CanonicalVariables;

    internal static string SearchPath(string sdk) =>
        OperatingSystem.IsWindows() ? sdk + Path.PathSeparator + Environment.SystemDirectory : sdk;

    internal static void Apply(IDictionary<string, string?> environment)
    {
        foreach (var (name, value) in CanonicalVariables)
        {
            environment[name] = value;
        }
    }

    internal static void ApplyProcess()
    {
        foreach (var (name, value) in CanonicalVariables)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    internal static Dictionary<string, string> CreateProfileEnvironment(
        string home,
        bool includeTemp = false,
        string? nugetPackages = null,
        bool? isWindows = null)
    {
        var windows = isWindows ?? OperatingSystem.IsWindows();
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["HOME"] = home,
            ["DOTNET_CLI_HOME"] = home,
        };
        if (windows)
        {
            environment["USERPROFILE"] = home;
            if (includeTemp)
            {
                environment["TEMP"] = home;
                environment["TMP"] = home;
                environment["SystemTemp"] = home;
            }
            environment["APPDATA"] = Path.Combine(home, "AppData", "Roaming");
            environment["LOCALAPPDATA"] = Path.Combine(home, "AppData", "Local");
            environment["PROGRAMFILES"] = Path.Combine(home, "PROGRAMFILES");
            environment["PROGRAMFILES(X86)"] = Path.Combine(home, "programfiles-x86");
        }
        foreach (var directory in environment.Values)
        {
            Directory.CreateDirectory(directory);
        }
        if (nugetPackages is not null)
        {
            environment["NUGET_PACKAGES"] = nugetPackages;
        }
        return environment;
    }

    internal static void ApplyProfile(
        IDictionary<string, string?> environment,
        string home,
        bool includeTemp = false,
        string? nugetPackages = null,
        bool? isWindows = null)
    {
        foreach (var (name, value) in CreateProfileEnvironment(home, includeTemp, nugetPackages, isWindows))
        {
            environment[name] = value;
        }
    }

    internal static void ApplyWindowsProfile(IDictionary<string, string?> environment, string scratch, bool isWindows)
    {
        if (!isWindows)
        {
            return;
        }

        ApplyProfile(environment, scratch, includeTemp: true, nugetPackages: Path.Combine(scratch, "packages"), isWindows: true);
    }
}

// Process-wide overrides are nested by the single active workspace in each tool.
internal sealed class EnvironmentScope : IDisposable
{
    private readonly Dictionary<string, string?> previous = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal void Set(string name, string value)
    {
        previous.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    internal void ApplyProfile(string home)
    {
        foreach (var (name, value) in IsolatedDotnet.CreateProfileEnvironment(home))
        {
            Set(name, value);
        }
    }

    public void Dispose()
    {
        foreach (var (name, value) in previous)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
        previous.Clear();
    }
}
