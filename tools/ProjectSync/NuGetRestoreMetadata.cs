using System.Text.Json;

namespace RulesMSBuild.ProjectSync;

// One snapshot per capture point, shared by lock and configuration validation.
// Extract owned values before disposing the document; no assets DOM is retained.
internal sealed record NuGetRestoreMetadata(string ProjectPath, string[] ConfigFilePaths, string[] Targets, string AssetsPath)
{
    // Each Restore can rewrite equal-length assets within one filesystem clock tick.
    internal static NuGetRestoreMetadata[] Read(string workspace) =>
        Directory.EnumerateFiles(workspace, "project.assets.json", SearchOption.AllDirectories).Select(Parse).ToArray();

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
