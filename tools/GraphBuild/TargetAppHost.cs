using System.Text.Json;
using Microsoft.Build.Execution;

namespace RulesMSBuild.GraphBuild;

internal sealed record TargetAppHost(string Rid, string Source)
{
    internal static TargetAppHost Parse(string request)
    {
        var host = JsonSerializer.Deserialize<TargetAppHost>(request) ?? throw new InvalidDataException("Missing target apphost");
        if (string.IsNullOrWhiteSpace(host.Rid) || string.IsNullOrWhiteSpace(host.Source))
        {
            throw new InvalidDataException("Target apphost requires non-empty Rid and Source");
        }
        // Resolve the declared input before the runner enters its staged workspace.
        return new(host.Rid, Path.GetFullPath(host.Source));
    }

    internal void Bind(ProjectInstance project)
    {
        // Preserve explicit runtime selections and the project's apphost policy.
        // Only the bundled framework has a matching template in the target SDK.
        string Value(string name) => project.GetPropertyValue(name);
        if (!Value("UseAppHost").Equals("true", StringComparison.OrdinalIgnoreCase) ||
            Value("RuntimeIdentifier") != "" || Value("AppHostRuntimeIdentifier") != "" ||
            Value("DefaultAppHostRuntimeIdentifier") != Value("NETCoreSdkRuntimeIdentifier") ||
            Value("AppHostSourcePath") != "" ||
            Value("TargetFrameworkVersion") != "v" + Value("BundledNETCoreAppTargetFrameworkVersion"))
        {
            return;
        }
        if (!File.Exists(Source))
        {
            throw new InvalidDataException("Missing target apphost template: " + Source);
        }
        // Let the SDK generate and sign the host. The target template is a
        // Bazel input, so no extra RID-specific Restore or download is needed.
        project.SetProperty("AppHostRuntimeIdentifier", Rid);
        project.SetProperty("AppHostSourcePath", Source);
        project.SetProperty("EnableAppHostPackDownload", "false");
    }
}
