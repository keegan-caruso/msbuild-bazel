using System.Security;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace RulesMSBuild.GraphBuild;

// Only the three SDK build inputs travel between actions. NuGet's diagnostic
// files include machine-local hashes and are never consumed by these builds.
internal static class PartitionRestore
{
    private const string Workspace = "__RULES_MSBUILD_WORKSPACE__";
    private const string Sdk = "__RULES_MSBUILD_SDK__";

    internal static void Create(GraphContract contract, string root, string sdk, string output, bool singleNode)
    {
        Validate(contract);
        Restore.Run(contract, root, sdk, singleNode);
        Transfer(contract, root, sdk, output, capture: true);
    }

    internal static void Apply(GraphContract contract, string root, string sdk, string assets, IReadOnlyDictionary<string, string>? links)
    {
        Validate(contract);
        Transfer(contract, root, sdk, assets, capture: false, links);
    }

    private static void Validate(GraphContract contract)
    {
        if (OperatingSystem.IsWindows() || !contract.StaticGraphRestoreEligible || contract.Restore is not null ||
            contract.PackageDigests?.Length > 0 || contract.EntryProperties?.Count > 0 || contract.ToolProperties?.Count > 0)
        {
            throw new InvalidDataException("Shared partition restore requires plain synchronized SDK projects");
        }
    }

    private static void Transfer(GraphContract contract, string root, string sdk, string assets, bool capture, IReadOnlyDictionary<string, string>? links = null)
    {
        var files = new ContractFiles(root, sdk, links);
        foreach (var project in contract.Projects.Keys)
        {
            if (contract.OwnedOnly && contract.ExternalProjects!.ContainsKey(project))
            {
                continue;
            }
            var source = files.ResolveInput(project);
            var directory = Path.Combine(Path.GetDirectoryName(source)!, "obj");
            var name = Path.GetFileName(source);
            foreach (var file in new[] { "project.assets.json", name + ".nuget.g.props", name + ".nuget.g.targets" })
            {
                var local = Path.Combine(directory, file);
                var portable = Path.Combine(assets, Path.GetRelativePath(root, local));
                var text = File.ReadAllText(capture ? local : portable);
                string Encode(string path) => file.EndsWith(".json", StringComparison.Ordinal)
                    ? JsonEncodedText.Encode(path, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString()
                    : SecurityElement.Escape(path)!;
                if (capture)
                {
                    if (text.Contains(Workspace, StringComparison.Ordinal) || text.Contains(Sdk, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException("Reserved restore placeholder in " + file);
                    }
                    text = text.Replace(Encode(root), Workspace).Replace(Encode(sdk), Sdk);
                }
                else
                {
                    text = text.Replace(Workspace, Encode(root)).Replace(Sdk, Encode(sdk));
                }
                var destination = capture ? portable : local;
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                using var writer = new StreamWriter(File.Open(destination, FileMode.CreateNew, FileAccess.Write));
                writer.Write(text);
            }
        }
    }
}
