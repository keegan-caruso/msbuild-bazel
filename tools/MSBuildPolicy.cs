namespace RulesMSBuild;

// Central policy for MSBuild properties, item kinds, and offline NuGet defaults
// owned by the rules_msbuild graph runner and ProjectSync.
internal static class MSBuildPolicy
{
    internal const string OfflineNuGetConfigXml =
        "<configuration><packageSources><clear/></packageSources><fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>";

    internal static readonly string[] SdkHostProperties =
    [
        "NetCoreSdkRoot",
        "NETCoreSdkBundledVersionsProps",
        "DOTNET_HOST_PATH",
    ];

    internal static readonly string[] RestoreSourceProperties =
    [
        "RestoreSources",
        "RestoreConfigFile",
        "RestorePackagesPath",
        "RestoreFallbackFolders",
        "RestoreAdditionalProjectSources",
        "RestoreAdditionalProjectFallbackFolders",
    ];

    internal static readonly string[] BuildRunnerProperties =
    [
        "PathMap",
        "UseSharedCompilation",
        "Deterministic",
        .. SdkHostProperties,
    ];

    internal static readonly string[] NonCompileItemKinds =
    [
        "EmbeddedResource",
        "Content",
        "None",
        "AdditionalFiles",
        "Analyzer",
        "EditorConfigFiles",
        "GlobalAnalyzerConfigFiles",
        "RazorGenerate",
    ];

    internal static readonly string[] TrackedFileItemKinds =
    [
        "Compile",
        .. NonCompileItemKinds,
    ];

    internal static readonly string[] NativeFileItemKinds =
    [
        "ClCompile",
        "ClInclude",
    ];

    internal static bool IsIgnoredWorkspaceEntry(string name, bool isDirectory, bool includeGeneratedToolDirs = true) =>
        name is ".git" or ".tools" or ".cache" or ".nuget" or "bin" or "obj" ||
        (includeGeneratedToolDirs && name is ".package-source" or ".cli") ||
        (isDirectory && name.StartsWith("bazel-", StringComparison.Ordinal));

    internal static bool IsOwnedBuildProperty(string name) =>
        BuildRunnerProperties.Contains(name, StringComparer.OrdinalIgnoreCase);

    internal static bool IsRestoreSourceProperty(string name) =>
        RestoreSourceProperties.Contains(name, StringComparer.OrdinalIgnoreCase);

    internal static bool IsOwnedRestoreProperty(string name) =>
        SdkHostProperties.Contains(name, StringComparer.OrdinalIgnoreCase) || IsRestoreSourceProperty(name);

    internal static bool IsOwnedMappingProperty(string name) =>
        IsOwnedBuildProperty(name) || IsRestoreSourceProperty(name);

    internal static bool IsReservedGraphProperty(string name) =>
        name.StartsWith("MSBuild", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Restore", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("_Bazel", StringComparison.OrdinalIgnoreCase) ||
        IsOwnedBuildProperty(name);

    internal static string BundledVersionsProps(string sdkDirectory) =>
        Path.Combine(sdkDirectory, "Microsoft.NETCoreSdk.BundledVersions.props");

    internal static string BundledVersionsProps(string sdkRoot, string sdkVersion) =>
        BundledVersionsProps(Path.Combine(sdkRoot, "sdk", sdkVersion));
}
