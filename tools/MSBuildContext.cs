namespace RulesMSBuild;

internal static class MSBuildContext
{
    private static readonly Lock Gate = new();
    private static string? engine;

    internal static void Bind(string sdk)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sdk));
        lock (Gate)
        {
            if (engine is not null)
            {
                if (!string.Equals(engine, normalized, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    throw new InvalidDataException("MSBuild SDK context changed; restart the graph process");
                }
                return;
            }
            engine = normalized;
            System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += (context, name) =>
            {
                var candidate = Path.Combine(engine, name.Name + ".dll");
                return File.Exists(candidate) ? context.LoadFromAssemblyPath(candidate) : null;
            };
        }
    }

    internal static void ConfigureEnvironment(string sdk, bool disableWorkloadResolver = false)
    {
        var sdkRoot = Path.GetDirectoryName(Path.GetDirectoryName(sdk))!;
        Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", Path.Combine(sdkRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        Environment.SetEnvironmentVariable("MSBUILD_EXE_PATH", Path.Combine(sdk, "MSBuild.dll"));
        Environment.SetEnvironmentVariable("MSBuildSDKsPath", Path.Combine(sdk, "Sdks"));
        if (disableWorkloadResolver)
        {
            Environment.SetEnvironmentVariable("MSBuildEnableWorkloadResolver", "false");
        }
    }
}
