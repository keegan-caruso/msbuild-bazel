using Microsoft.Build.Execution;

namespace RulesMSBuild.ProjectSync;

// WPF restores a generated SDK project for each VC owner. Only its reviewed
// project may supply the package closure for the corresponding native node.
internal sealed record CppCliHelper(string Project, string Sha256, string TargetFramework, string RuntimeIdentifier)
{
    internal static string LockPath(string native) =>
        NuGetLocks.Named(native).Replace('\\', '/');

    internal string StagedLockPath() =>
        Path.Combine(Path.GetDirectoryName(Project)!, "packages.lock.json").Replace('\\', '/');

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
        if (Path.GetExtension(WorkspaceView.Safe(native)) != ".vcxproj" ||
            string.IsNullOrEmpty(Project) || !WorkspaceView.Safe(Project).Split('/').Contains("obj") ||
            Sha256 is not { Length: 64 } || !Sha256.All(char.IsAsciiHexDigit) ||
            string.IsNullOrEmpty(TargetFramework) || string.IsNullOrEmpty(RuntimeIdentifier))
        {
            throw new InvalidDataException("Invalid C++/CLI helper binding: " + native);
        }
        CppHelperBinding.Target(native, Project);
    }

    internal void ValidateNode(string root, ProjectInstance node) =>
        CppHelperBinding.ValidateNode(root, node, Project, TargetFramework, RuntimeIdentifier);

    internal void Verify(string root, NuGetRestoreMetadata[] metadata)
    {
        var path = Path.Combine(root, Project);
        if (!File.Exists(path) || !NuGetUpdate.Digest(path).Equals(Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Generated C++/CLI helper digest mismatch: " + Project);
        }

        var matches = metadata.Where(item => RelativePathComponents.LogicalRelative(root, item.ProjectPath) == Project).ToArray();
        if (matches.Length != 1 || !matches[0].Targets.ToHashSet(StringComparer.Ordinal).SetEquals(
            [TargetFramework, TargetFramework + "/" + RuntimeIdentifier]))
        {
            throw new InvalidDataException("Missing or incompatible C++/CLI helper assets: " + Project);
        }
    }
}
