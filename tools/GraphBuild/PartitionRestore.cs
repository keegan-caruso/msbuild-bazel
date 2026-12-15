using System.Security;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace RulesMSBuild.GraphBuild;

// Transfer the three SDK build inputs and any restored packages. Diagnostic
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
        if (contract.PackageDigests is { Length: > 0 })
        {
            TransferPackages(root, sdk, output, capture: true);
        }
    }

    internal static GraphContract Apply(GraphContract contract, string root, string sdk, string assets, IReadOnlyDictionary<string, string>? links)
    {
        Validate(contract);
        Transfer(contract, root, sdk, assets, capture: false, links);
        if (contract.PackageDigests is not { Length: > 0 })
        {
            return contract;
        }
        var packages = TransferPackages(root, sdk, assets, capture: false);
        return contract with
        {
            SharedInputs = contract.SharedInputs.Concat(packages).ToArray()
        };
    }

    private static void Validate(GraphContract contract)
    {
        var eligible = contract.PackageDigests is { Length: > 0 }
            ? contract.ExternalProjects is null && contract.DefinitionDigests is { Count: > 0 }
            : contract.StaticGraphRestoreEligible;
        if (!eligible || OperatingSystem.IsWindows() || contract.Restore is not null ||
            contract.EntryProperties?.Count > 0 || contract.ToolProperties?.Count > 0)
        {
            throw new InvalidDataException("Portable Restore requires synchronized SDK projects");
        }
    }

    // The package layout is a declared tree input. Build gets a private copy
    // so package targets cannot modify Bazel's cached files. Only NuGet's own
    // metadata embeds the local feed path. Package payloads stay byte-for-byte.
    private static List<string> TransferPackages(string root, string sdk, string assets, bool capture)
    {
        var source = capture ? root : assets;
        var destination = capture ? assets : root;
        var packages = Path.Combine(source, ".nuget");
        var paths = new List<string>();
        if (!Directory.Exists(packages))
        {
            return paths;
        }
        foreach (var file in Directory.EnumerateFiles(packages, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var relative = RelativePathComponents.LogicalRelative(source, file);
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (relative.Split('/') is [".nuget", _, _, ".nupkg.metadata"])
            {
                Relocate(file, target, root, sdk, capture, json: true);
            }
            else
            {
                File.Copy(file, target);
            }
            paths.Add(relative);
        }
        return paths;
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
                var destination = capture ? portable : local;
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                Relocate(capture ? local : portable, destination, root, sdk, capture, file.EndsWith(".json", StringComparison.Ordinal));
            }
        }
    }

    private static void Relocate(string source, string destination, string root, string sdk, bool capture, bool json)
    {
        var text = File.ReadAllText(source);
        string Encode(string path) => json
            ? JsonEncodedText.Encode(path, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString()
            : SecurityElement.Escape(path)!;
        if (capture)
        {
            if (text.Contains(Workspace, StringComparison.Ordinal) || text.Contains(Sdk, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Reserved restore placeholder in " + source);
            }
            text = text.Replace(Encode(root), Workspace).Replace(Encode(sdk), Sdk);
        }
        else
        {
            text = text.Replace(Workspace, Encode(root)).Replace(Sdk, Encode(sdk));
        }
        using var writer = new StreamWriter(File.Open(destination, FileMode.CreateNew, FileAccess.Write));
        writer.Write(text);
    }
}
