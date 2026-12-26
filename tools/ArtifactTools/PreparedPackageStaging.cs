using System.Text.Json;

namespace RulesMSBuild.ArtifactTools;

internal sealed record PreparedFileEntry(string Digest, int Mode);
internal sealed record RestorePackageManifest(int Version, string Key, string SdkDigest, Dictionary<string, PreparedFileEntry> Files);

internal static class PreparedPackageStaging
{
    // Bazel can normalize tree artifact permissions to 0555. Never chmod the
    // shared artifact. Stage packages only when their original modes differ.
    internal static void StagePackages(string source, string staging)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException();
        }
        var manifest = JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(source, "manifest.json")), ArtifactJson.Default.RestorePackageManifest)
            ?? throw new InvalidDataException("Missing prepared Restore manifest");
        var sourceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        var inputs = ResolveInputs(sourceRoot, manifest.Files.Keys.Where(static relative => relative.StartsWith(".nuget/", StringComparison.Ordinal)));
        var stage = false;
        foreach (var (relative, path) in inputs)
        {
            var mode = manifest.Files[relative].Mode;
            if ((mode & ~0x1FF) != 0)
            {
                throw new InvalidDataException("Invalid prepared package mode: " + relative);
            }
            stage |= (int)File.GetUnixFileMode(path) != mode;
        }
        if (!stage)
        {
            return;
        }
        foreach (var (relative, path) in inputs)
        {
            var target = Path.Combine(staging, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(path, target);
            File.SetUnixFileMode(target, (UnixFileMode)manifest.Files[relative].Mode);
        }
    }

    internal static string RealPath(string path) => RealPath(path, 0);

    private static string RealPath(string path, int depth)
    {
        if (depth > 64)
        {
            throw new IOException("Too many symbolic links while resolving: " + path);
        }
        var full = Path.GetFullPath(path);
        var current = Path.GetPathRoot(full)!;
        foreach (var part in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.LinkTarget is not null)
            {
                var target = info.ResolveLinkTarget(returnFinalTarget: false) ?? throw new IOException("Broken link: " + current);
                current = RealPath(target.FullName, depth + 1);
            }
        }
        return current;
    }

    private static Dictionary<string, string> ResolveInputs(string root, IEnumerable<string> relatives)
    {
        var checkedPaths = new HashSet<string>(StringComparer.Ordinal) { root };
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var relative in relatives.Distinct(StringComparer.Ordinal))
        {
            if (!RelativePathComponents.IsSafeRelative(relative))
            {
                throw new InvalidDataException("Expected a workspace-relative path: " + relative);
            }
            var path = Path.GetFullPath(relative, root);
            for (var current = path; checkedPaths.Add(current); current = Path.GetDirectoryName(current)!)
            {
                if (new FileInfo(current).LinkTarget is not null || new DirectoryInfo(current).LinkTarget is not null)
                {
                    throw new InvalidDataException("Symlinks are not supported in graph contracts: " + relative);
                }
            }
            paths.Add(relative, path);
        }
        return paths;
    }
}
