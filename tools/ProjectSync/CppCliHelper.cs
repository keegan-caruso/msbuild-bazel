using Microsoft.Build.Execution;

namespace RulesMSBuild.ProjectSync;

// WPF restores a generated SDK project for each VC owner. Only its reviewed
// project may supply the package closure for the corresponding native node.
internal sealed record CppCliHelper(string Project, string Sha256, string TargetFramework, string RuntimeIdentifier)
{
    internal static string LockPath(string native) => CppCliOutputPaths.StableLockPath(native);

    internal string StagedLockPath() => CppCliOutputPaths.StagedLockPath(Project);

    internal void StageLock(string root, string native)
    {
        var stable = Path.Combine(root, LockPath(native));
        if (!File.Exists(stable))
        {
            throw new InvalidDataException("Missing C++/CLI helper lock: " + LockPath(native));
        }
        var staged = Path.Combine(root, StagedLockPath());
        Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
        File.Copy(stable, staged);
    }

    internal void Validate(string native)
    {
        WorkspaceView.Safe(native);
        if (!string.IsNullOrEmpty(Project))
        {
            WorkspaceView.Safe(Project);
        }
        CppCliOutputPaths.ValidateContract(native, Project, Sha256, TargetFramework, RuntimeIdentifier, "Invalid C++/CLI helper binding: ");
    }

    internal void ValidateNode(string root, ProjectInstance node) =>
        CppHelperBinding.ValidateNode(root, node, Project, TargetFramework, RuntimeIdentifier);

    internal void Verify(string root, NuGetRestoreMetadata[] metadata)
    {
        var path = Path.Combine(root, Project);
        CppCliOutputPaths.VerifyHelperDigest(path, Sha256, Project);

        var matches = metadata.Where(item => RelativePathComponents.NativeComparer.Equals(RelativePathComponents.LogicalRelative(root, item.ProjectPath), Project)).ToArray();
        if (matches.Length != 1 || !CppCliOutputPaths.HasExpectedTargets(matches[0].Targets, TargetFramework, RuntimeIdentifier))
        {
            throw new InvalidDataException("Missing or incompatible C++/CLI helper assets: " + Project);
        }
    }
}
