using Microsoft.Build.Execution;

namespace RulesMSBuild;

// WPF imports both targets. Only the owner's exact generated project shape
// selects a target. Never pass a caller-supplied target name to MSBuild.
internal static class CppHelperBinding
{
    // Restore-only signal for reviewed native imports. Never inherit this
    // from the invoking shell during project evaluation or compilation.
    internal const string RestorePhase = "_BazelCppRestore";
    internal const string CppCliTarget = "CppCliHelper";
    internal const string CppTarget = "CppHelper";

    internal static bool IsNativeProject(string path) => Path.GetExtension(path).Equals(".vcxproj", StringComparison.OrdinalIgnoreCase);

    internal static bool HasHelperTarget(ProjectInstance project) =>
        project.Targets.ContainsKey(CppCliTarget) || project.Targets.ContainsKey(CppTarget);

    internal static string Target(string owner, string project)
    {
        var name = Path.GetFileNameWithoutExtension(owner);
        if (project.EndsWith($"/CppCliSupport/CppClrSupport_{name}.csproj", StringComparison.Ordinal))
        {
            return CppCliTarget;
        }
        if (project.EndsWith($"/CppSupport/CppSupport_{name}.csproj", StringComparison.Ordinal))
        {
            return CppTarget;
        }
        throw new InvalidDataException("Invalid C++/CLI helper binding: " + owner);
    }

    internal static void ValidateNode(string root, ProjectInstance node, string project, string framework, string rid)
    {
        var target = Target(node.FullPath, project);
        var native = target == CppTarget;
        var intermediate = node.GetPropertyValue("IntermediateOutputPath");
        var matches = native
            ? node.GetPropertyValue("CLRSupport") == "false" && node.GetPropertyValue("ManagedCxx") == "false" &&
              node.GetPropertyValue("ConfigurationType") is "StaticLibrary" or "DynamicLibrary" &&
              node.GetPropertyValue("RestoreProjectStyle") is "" or "Unknown" && node.GetPropertyValue("Architecture") == "x64" &&
              !node.GetPropertyValue("RepoLocation").Equals("Internal", StringComparison.OrdinalIgnoreCase)
            : node.GetPropertyValue("CLRSupport") == "NetCore" && node.GetPropertyValue("ConfigurationType") == "DynamicLibrary" &&
              node.GetPropertyValue("ManagedCxx") is "" or "true" && node.GetPropertyValue("RestoreProjectStyle") == "Unknown";
        if (!matches || !node.Targets.ContainsKey(target) || intermediate.Length == 0 ||
            framework != node.GetPropertyValue("TargetFramework") ||
            rid != "win-" + node.GetPropertyValue("Architecture"))
        {
            throw new InvalidDataException("C++/CLI helper does not match evaluated project: " + node.FullPath);
        }
        var directory = Path.GetFullPath(intermediate, Path.GetDirectoryName(node.FullPath)!);
        var expected = Path.Combine(directory, native ? "CppSupport" : "CppCliSupport", Path.GetFileName(project));
        if (!RelativePathComponents.NativeComparer.Equals(project, RelativePathComponents.LogicalRelative(root, expected)))
        {
            throw new InvalidDataException("C++/CLI helper does not match evaluated project: " + node.FullPath);
        }
    }
}

// Helper Restore may use a sibling directory selected by Directory.Build.props.
// Keep it below the helper's obj root and reject broad parent ownership.
internal static class CppCliOutputPaths
{
    internal static string StableLockPath(string native) => NuGetLocks.Named(native).Replace('\\', '/');

    internal static string HelperDirectory(string project) => Path.GetDirectoryName(project)!.Replace('\\', '/');

    internal static string StagedLockPath(string project) =>
        Path.Combine(Path.GetDirectoryName(project)!, "packages.lock.json").Replace('\\', '/');

    internal static void ValidateContract(
        string native,
        string project,
        string sha256,
        string targetFramework,
        string runtimeIdentifier,
        string errorPrefix)
    {
        if (!RelativePathComponents.IsSafeRelative(native) || !CppHelperBinding.IsNativeProject(native) ||
            string.IsNullOrEmpty(project) || !RelativePathComponents.IsSafeRelative(project) ||
            !project.Split('/').Contains("obj") ||
            sha256 is not { Length: 64 } || !sha256.All(char.IsAsciiHexDigit) ||
            string.IsNullOrEmpty(targetFramework) || string.IsNullOrEmpty(runtimeIdentifier))
        {
            throw new InvalidDataException(errorPrefix + native);
        }
        CppHelperBinding.Target(native, project);
    }

    internal static bool HasExpectedTargets(IEnumerable<string> targets, string targetFramework, string runtimeIdentifier) =>
        targets.ToHashSet(StringComparer.Ordinal).SetEquals([targetFramework, targetFramework + "/" + runtimeIdentifier]);

    internal static string VerifyHelperDigest(string path, string expectedSha256, string logicalProject)
    {
        if (!File.Exists(path))
        {
            throw new InvalidDataException("Generated C++/CLI helper digest mismatch: " + logicalProject);
        }
        var digest = FileDigests.Sha256Lower(path);
        if (!digest.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Generated C++/CLI helper digest mismatch: " + logicalProject);
        }
        return digest;
    }

    internal static void VerifyRequiredOutputs(IEnumerable<string> requiredOutputs, Func<string, string> resolve)
    {
        foreach (var output in requiredOutputs)
        {
            if (!File.Exists(resolve(output)))
            {
                throw new InvalidDataException("Missing C++/CLI helper Restore output: " + output);
            }
        }
    }

    internal static string[] Outputs(string project, string directory) => [project,
        StagedLockPath(project),
        directory + "/project.assets.json",
        directory + "/" + Path.GetFileName(project) + ".nuget.g.props",
        directory + "/" + Path.GetFileName(project) + ".nuget.g.targets",
        directory + "/" + Path.GetFileName(project) + ".nuget.dgspec.json",
        directory + "/project.nuget.cache"];

    internal static bool IsReferenceCache(string project, string path) =>
        Path.GetFileName(path) == Path.GetFileNameWithoutExtension(project) + ".assets.cache" ||
        Path.GetFileName(path) == Path.GetFileName(project) + ".AssemblyReference.cache";

    internal static void ValidateReferenceCaches(string project, string directory, string[] paths)
    {
        if (paths.Length > 2 || paths.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length ||
            paths.Any(path => !RelativePathComponents.IsSafeRelative(path) || !path.StartsWith(directory + "/", StringComparison.Ordinal) ||
                !IsReferenceCache(project, path)))
        {
            throw new InvalidDataException("Invalid C++/CLI helper reference cache paths: " + project);
        }
    }

    internal static void ValidateAssetsDirectory(string project, string directory)
    {
        var parts = project.Split('/');
        var index = Array.LastIndexOf(parts, "obj");
        var root = string.Join('/', parts.Take(index + 1));
        var projectDirectory = HelperDirectory(project);
        if (!RelativePathComponents.IsSafeRelative(project) || !RelativePathComponents.IsSafeRelative(directory) ||
            index < 0 || !directory.StartsWith(root + "/", StringComparison.Ordinal) ||
            directory != projectDirectory && projectDirectory.StartsWith(directory + "/", StringComparison.Ordinal))
        {
            throw new InvalidDataException("C++/CLI helper assets require a dedicated directory below the helper obj root: " + directory);
        }
    }

    internal static bool Overlaps(string first, string second) =>
        first.Equals(second, StringComparison.OrdinalIgnoreCase) ||
        first.StartsWith(second + "/", StringComparison.OrdinalIgnoreCase) ||
        second.StartsWith(first + "/", StringComparison.OrdinalIgnoreCase);
}
