using System.Text.Json;
using System.Text.Json.Serialization;

namespace RulesMSBuild;

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(RestoreManifest))]
internal sealed partial class RestoreJson : JsonSerializerContext;

internal sealed record PreparedFile(string Digest, int Mode);
internal sealed record RestoreManifest(int Version, string Key, string SdkDigest, Dictionary<string, PreparedFile> Files);

internal static class PreparedPackageStaging
{
    internal const int AllowedUnixModeMask = 0x1FF;

    internal static bool Contains(string relative) => relative.StartsWith(".nuget/", StringComparison.Ordinal);

    // Bazel can normalize tree artifact permissions to 0555. Never chmod the
    // shared artifact. Stage packages only when their original modes differ.
    internal static void StagePackages(string source, string staging)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException();
        }
        var manifest = JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(source, "manifest.json")), RestoreJson.Default.RestoreManifest)
            ?? throw new InvalidDataException("Missing prepared Restore manifest");
        var sourceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        var inputs = ResolveInputs(sourceRoot, manifest.Files.Keys.Where(Contains));
        var stage = false;
        foreach (var (relative, path) in inputs)
        {
            var mode = manifest.Files[relative].Mode;
            if ((mode & ~AllowedUnixModeMask) != 0)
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

    private static Dictionary<string, string> ResolveInputs(string root, IEnumerable<string> relatives)
    {
        var checkedPaths = new HashSet<string>(RelativePathComponents.NativeComparer) { root };
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var relative in relatives.Distinct(StringComparer.Ordinal))
        {
            if (!RelativePathComponents.IsSafeRelative(relative))
            {
                throw new InvalidDataException("Expected a workspace-relative path: " + relative);
            }
            var path = Path.GetFullPath(relative, root);
            for (string? current = path; !RelativePathComponents.NativeComparer.Equals(current, root); current = Path.GetDirectoryName(current))
            {
                if (current is null)
                {
                    throw new InvalidDataException("Path outside graph root: " + relative);
                }
                if (!checkedPaths.Add(current))
                {
                    break;
                }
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
