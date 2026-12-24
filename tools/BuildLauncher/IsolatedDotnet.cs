namespace RulesMSBuild.BuildLauncher;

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

    internal static void ApplyWindowsProfile(IDictionary<string, string?> environment, string scratch, bool isWindows)
    {
        if (!isWindows)
        {
            return;
        }

        environment["USERPROFILE"] = environment["TEMP"] = environment["TMP"] = environment["SystemTemp"] = scratch;
        foreach (var (name, folder) in new[]
        {
            ("APPDATA", "APPDATA"),
            ("LOCALAPPDATA", "LOCALAPPDATA"),
            ("PROGRAMFILES", "PROGRAMFILES"),
            ("PROGRAMFILES(X86)", "programfiles-x86"),
        })
        {
            environment[name] = Directory.CreateDirectory(Path.Combine(scratch, folder)).FullName;
        }
        environment["NUGET_PACKAGES"] = Path.Combine(scratch, "packages");
    }
}
