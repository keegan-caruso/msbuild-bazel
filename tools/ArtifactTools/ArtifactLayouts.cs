using System.Text.Json;

namespace RulesMSBuild.ArtifactTools;

internal sealed record LayoutRequest(string Output);
internal sealed record LayoutEntry(string Source, string Path, bool Directory = false, string? Copies = null);
internal sealed record RuntimeHost(string Directory, string EntryPoint, string LaunchMode = "dotnet", string RuntimeIdentifier = "", string Version = "", Dictionary<string, string>? Environment = null, string? EntryFile = null);

internal static class ArtifactLayouts
{
    internal static void Compose(LayoutRequest request, string manifest)
    {
        Directory.CreateDirectory(request.Output);
        Stage(
            File.ReadLines(manifest).Select(static line => JsonSerializer.Deserialize(line, ArtifactJson.Default.LayoutEntry)!),
            request.Output);
    }

    internal static void Stage(
        IEnumerable<LayoutEntry> entries,
        string destinationRoot,
        Func<string, string>? resolveSource = null,
        bool copyDirectoryContents = false,
        Action<string, string>? copyFile = null)
    {
        resolveSource ??= static path => path;
        copyFile ??= Program.Copy;
        var indexes = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.Copies is { Length: > 0 } index)
            {
                if (!indexes.TryGetValue(index, out var names))
                {
                    names = JsonSerializer.Deserialize(File.ReadAllText(resolveSource(index)), ArtifactJson.Default.HashSetString)
                        ?? throw new InvalidDataException("Missing runtime copy index");
                    indexes.Add(index, names);
                }
                if (!names.Contains(Path.GetFileName(entry.Path)))
                {
                    continue;
                }
            }
            if (entry.Directory)
            {
                var targetRoot = entry.Path is "" or "." ? destinationRoot : Staging.Under(destinationRoot, entry.Path);
                Directory.CreateDirectory(targetRoot);
                if (copyDirectoryContents)
                {
                    var source = resolveSource(entry.Source);
                    foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                    {
                        copyFile(file, Staging.Under(targetRoot, RelativePathComponents.LogicalRelative(source, file)));
                    }
                }
            }
            else
            {
                // The manifest lists individual Bazel inputs. Sandbox symlinks
                // are valid here; never recursively discover files through them.
                copyFile(resolveSource(entry.Source), Staging.Under(destinationRoot, entry.Path));
            }
        }
    }
}
