using System.Security;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace RulesMSBuild.GraphBuild;

// Transfer the three SDK build inputs and any restored packages. Diagnostic
// files include machine-local hashes and are never consumed by these builds.
internal static class PartitionRestore
{
    private const string LibraryMarker = "managed-libraries";
    private const string Workspace = "__RULES_MSBUILD_WORKSPACE__";
    private const string Sdk = "__RULES_MSBUILD_SDK__";

    internal static void Create(GraphContract contract, string root, string sdk, string output, bool singleNode)
    {
        Validate(contract);
        Restore.Run(contract, root, sdk, singleNode);
        Transfer(contract, root, sdk, output, capture: true);
        if (contract.PackageDigests is { Length: > 0 })
        {
            TransferPackages(root, sdk, output, contract, capture: true);
        }
    }

    internal static GraphContract Apply(GraphContract contract, string root, string sdk, string assets, Dictionary<string, string>? links)
    {
        Validate(contract);
        Transfer(contract, root, sdk, assets, capture: false, links);
        if (contract.PackageDigests is not { Length: > 0 })
        {
            return contract;
        }
        if (contract.ExternalProjects is not null && !File.Exists(Path.Combine(assets, LibraryMarker)))
        {
            throw new InvalidDataException("Partitioned package builds require plain managed library assets. Use whole-graph Build.");
        }
        var packages = TransferPackages(root, sdk, assets, contract, capture: false, links);
        return contract with
        {
            SharedInputs = contract.SharedInputs.Concat(packages).ToArray()
        };
    }

    private static void Validate(GraphContract contract)
    {
        var eligible = contract.PackageDigests is { Length: > 0 }
            ? contract.DefinitionDigests is { Count: > 0 }
            : contract.StaticGraphRestoreEligible;
        if (!eligible || OperatingSystem.IsWindows() || contract.Restore is not null ||
            contract.EntryProperties?.Count > 0 || contract.ToolProperties?.Count > 0)
        {
            throw new InvalidDataException("Portable Restore requires synchronized SDK projects");
        }
    }

    // Only plain managed libraries can be projected. An imported package
    // target could read any file, including files from another package.
    private static List<string> TransferPackages(string root, string sdk, string assets, GraphContract contract, bool capture,
        Dictionary<string, string>? links = null)
    {
        var source = capture ? root : assets;
        var destination = capture ? assets : root;
        var packages = Path.Combine(source, ".nuget");
        // Standalone execution can see other groups' files in the output
        // tree. Read only the package roots requested by the owned projects.
        var directories = !capture && contract.ExternalProjects is not null
            ? contract.Projects.Keys.Where(project => !contract.ExternalProjects.ContainsKey(project))
                .SelectMany(project => NuGetLocks.PackagePaths(Path.Combine(root, project))).Distinct(StringComparer.Ordinal)
                .Select(path => Path.Combine(packages, path))
            : Directory.Exists(packages) ? [packages] : Array.Empty<string>();
        var files = directories.SelectMany(directory => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            .Select(file => RelativePathComponents.LogicalRelative(source, file)).Order(StringComparer.Ordinal).ToArray();
        var selected = capture ? LibraryAssets.Select(contract.Projects.Keys, root, files) : null;
        if (capture && selected is null && Environment.GetEnvironmentVariable("RULES_MSBUILD_SCOPED_RESTORE") == "1")
        {
            throw new InvalidDataException("Partitioned package builds require plain managed library assets. Use whole-graph Build.");
        }
        if (selected is not null)
        {
            File.WriteAllBytes(Path.Combine(assets, LibraryMarker), []);
        }
        var link = !capture && File.Exists(Path.Combine(assets, LibraryMarker));
        var paths = new List<string>();
        foreach (var relative in files)
        {
            if (selected is not null && !LibraryAssets.Keep(relative, selected))
            {
                continue;
            }
            var file = Path.Combine(source, relative);
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (relative.Split('/') is [".nuget", _, _, ".nupkg.metadata"])
            {
                Relocate(file, target, root, sdk, capture, json: true);
            }
            else if (link && links is not null && ContractFiles.IsReadOnlyMode(file))
            {
                // ContractFiles rechecks these exact link targets and read-only modes after Build.
                using var timing = GraphProfile.Measure("packageLink", PayloadLength(file));
                File.CreateSymbolicLink(target, file);
                links.Add(relative, file);
            }
            else
            {
                using var timing = GraphProfile.Measure("packageCopy", PayloadLength(file));
                File.Copy(file, target);
            }
            paths.Add(relative);
        }
        return paths;
    }

    private static long PayloadLength(string path)
    {
        if (!GraphProfile.Enabled)
        {
            return 0;
        }
        var file = new FileInfo(path);
        return (file.ResolveLinkTarget(returnFinalTarget: true) as FileInfo ?? file).Length;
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
            var encodedRoot = Encode(root);
            var encodedSdk = Encode(sdk);
            text = encodedSdk.Length >= encodedRoot.Length
                ? text.Replace(encodedSdk, Sdk).Replace(encodedRoot, Workspace)
                : text.Replace(encodedRoot, Workspace).Replace(encodedSdk, Sdk);
        }
        else
        {
            text = text.Replace(Workspace, Encode(root)).Replace(Sdk, Encode(sdk));
        }
        using var writer = new StreamWriter(File.Open(destination, FileMode.CreateNew, FileAccess.Write));
        writer.Write(text);
    }
}
