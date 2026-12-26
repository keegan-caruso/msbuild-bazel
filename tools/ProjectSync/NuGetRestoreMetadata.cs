using System.Text.Json;

namespace RulesMSBuild.ProjectSync;

// One snapshot per capture point, shared by lock and configuration validation.
// Extract owned values before disposing the document; no assets DOM is retained.
internal sealed record NuGetRestoreMetadata(string ProjectPath, string[] ConfigFilePaths, string[] Targets, string AssetsPath)
{
    internal static NuGetRestoreMetadata[] Read(
        string workspace,
        Dictionary<string, (DateTime LastWriteTimeUtc, long Length, NuGetRestoreMetadata Value)>? cache = null) =>
        Directory.GetFiles(workspace, "project.assets.json", SearchOption.AllDirectories).Select(assets =>
        {
            if (cache is not null)
            {
                var info = new FileInfo(assets);
                if (cache.TryGetValue(assets, out var cached) &&
                    cached.LastWriteTimeUtc == info.LastWriteTimeUtc &&
                    cached.Length == info.Length)
                {
                    return cached.Value;
                }
                var parsed = Parse(assets);
                cache[assets] = (info.LastWriteTimeUtc, info.Length, parsed);
                return parsed;
            }
            return Parse(assets);
        }).ToArray();

    private static NuGetRestoreMetadata Parse(string assets)
    {
        using var stream = File.OpenRead(assets);
        using var document = JsonDocument.Parse(stream);
        var restore = document.RootElement.GetProperty("project").GetProperty("restore");
        return new NuGetRestoreMetadata(
            restore.GetProperty("projectPath").GetString()!,
            restore.GetProperty("configFilePaths").EnumerateArray().Select(item => item.GetString()!).ToArray(),
            document.RootElement.GetProperty("targets").EnumerateObject().Select(target => target.Name).ToArray(),
            assets);
    }
}
