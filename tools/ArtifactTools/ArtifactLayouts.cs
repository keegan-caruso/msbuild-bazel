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
        var indexes = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(manifest))
        {
            var input = JsonSerializer.Deserialize(line, ArtifactJson.Default.LayoutEntry)!;
            if (input.Copies is { } index)
            {
                if (!indexes.TryGetValue(index, out var names))
                {
                    names = JsonSerializer.Deserialize(File.ReadAllText(index), ArtifactJson.Default.HashSetString)
                        ?? throw new InvalidDataException("Missing runtime copy index");
                    indexes.Add(index, names);
                }
                if (!names.Contains(Path.GetFileName(input.Path)))
                {
                    continue;
                }
            }
            var destination = input.Directory && input.Path == "." ? request.Output : Path.Combine(request.Output, Program.Safe(input.Path));
            if (input.Directory)
            {
                Directory.CreateDirectory(destination);
            }
            else
            {
                // The manifest lists individual Bazel inputs. Sandbox symlinks
                // are valid here; never recursively discover files through them.
                Program.Copy(input.Source, destination);
            }
        }
    }
}
