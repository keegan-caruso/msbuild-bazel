using System.Security;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace RulesMSBuild.GraphBuild;

// Transfer the three SDK build inputs and any restored packages. Diagnostic
// files include machine-local hashes and are never consumed by these builds.
internal static class PartitionRestore
{
    private const string LibraryMarker = "managed-libraries";
    private const string GroupFallback = "restore-in-build.json";
    private const string PackageSource = ".package-source";
    private const string Workspace = "__RULES_MSBUILD_WORKSPACE__";
    private const string Sdk = "__RULES_MSBUILD_SDK__";

    internal static void Create(GraphContract contract, string root, string sdk, string output, bool singleNode, bool scopedRestore)
    {
        if (contract.GroupRestoreEligible == false)
        {
            WriteGroupFallback(root, output, null);
            return;
        }
        Validate(contract);
        var archiveDigests = contract.GroupRestoreEligible == true && contract.PackageDigests is { Length: > 0 }
            ? SourceArchives(root).ToDictionary(path => path, ContractFiles.Digest, StringComparer.Ordinal)
            : null;
        Restore.Run(contract, root, sdk, singleNode, packageContentDigests: archiveDigests);
        var paths = new RestorePaths(root, sdk);
        if (contract.PackageDigests is { Length: > 0 })
        {
            var packages = Path.Combine(root, ".nuget");
            var files = PackageFiles(root, Directory.Exists(packages) ? [packages] : []);
            var selected = LibraryAssets.Select(contract.Projects.Keys, root, files);
            if (selected is null && contract.GroupRestoreEligible == true)
            {
                WriteGroupFallback(root, output, archiveDigests);
                return;
            }
            if (scopedRestore && selected is null)
            {
                throw new InvalidDataException("Partitioned package builds require plain managed library assets. Use whole-graph Build.");
            }
            if (selected is not null)
            {
                File.WriteAllBytes(Path.Combine(output, LibraryMarker), []);
                files = files.Where(relative => LibraryAssets.Keep(relative, selected)).ToArray();
            }
            TransferPackages(files, root, output, paths.Capture);
        }
        foreach (var (local, portable) in ProjectAssets(contract, new(root, sdk), output))
        {
            paths.Capture(local, portable);
        }
    }

    private static string[] SourceArchives(string root)
    {
        var source = Path.Combine(root, PackageSource);
        return Directory.Exists(source) ? Directory.GetFiles(source, "*.nupkg") : [];
    }

    private static void WriteGroupFallback(string root, string output, IReadOnlyDictionary<string, string>? archiveDigests)
    {
        var verified = new SortedDictionary<string, string>(StringComparer.Ordinal);
        Directory.CreateDirectory(output);
        foreach (var source in SourceArchives(root))
        {
            var name = Path.GetFileName(source);
            var directory = Directory.CreateDirectory(Path.Combine(output, PackageSource)).FullName;
            File.Copy(source, Path.Combine(directory, name));
            if (archiveDigests?.TryGetValue(source, out var digest) == true)
            {
                verified.Add(name, digest);
            }
        }
        File.WriteAllText(Path.Combine(output, GroupFallback), JsonSerializer.Serialize(verified));
    }

    internal static Dictionary<string, string>? StageGroupFallback(GraphContract contract, string assets, string root)
    {
        var receipt = Path.Combine(assets, GroupFallback);
        if (contract.GroupRestoreEligible is null || !File.Exists(receipt))
        {
            return null;
        }
        var recorded = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(receipt)) ??
            throw new InvalidDataException("Missing group Restore fallback receipt");
        var verified = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var source in SourceArchives(assets))
        {
            var name = Path.GetFileName(source);
            var directory = Directory.CreateDirectory(Path.Combine(root, PackageSource)).FullName;
            var destination = Path.Combine(directory, name);
            File.Copy(source, destination);
            if (recorded.TryGetValue(name, out var digest))
            {
                verified.Add(destination, digest);
            }
        }
        return verified;
    }

    internal static GraphContract Apply(GraphContract contract, string root, string sdk, string assets, InputLinks? links)
    {
        Validate(contract);
        var paths = new RestorePaths(root, sdk);
        foreach (var (local, portable) in ProjectAssets(contract, new(root, sdk, links), assets))
        {
            paths.Apply(portable, local);
        }
        if (contract.PackageDigests is not { Length: > 0 })
        {
            return contract;
        }
        if (contract.ExternalProjects is not null && !File.Exists(Path.Combine(assets, LibraryMarker)))
        {
            throw new InvalidDataException("Partitioned package builds require plain managed library assets. Use whole-graph Build.");
        }
        var packageRoot = Path.Combine(assets, ".nuget");
        // Standalone execution may see other groups' files. Read only owned package roots.
        var directories = contract.ExternalProjects is not null
            ? contract.Projects.Keys.Where(project => !contract.ExternalProjects.ContainsKey(project))
                .SelectMany(project => NuGetLocks.PackagePaths(Path.Combine(root, project))).Distinct(StringComparer.Ordinal)
                .Select(path => Path.Combine(packageRoot, path))
            : Directory.Exists(packageRoot) ? [packageRoot] : Array.Empty<string>();
        var packages = PackageFiles(assets, directories);
        TransferPackages(packages, assets, root, paths.Apply, File.Exists(Path.Combine(assets, LibraryMarker)) ? links : null);
        return contract with
        {
            SharedInputs = contract.SharedInputs.Concat(packages).ToArray()
        };
    }

    private static void Validate(GraphContract contract)
    {
        var eligible = contract.GroupRestoreEligible != false && (contract.GroupRestoreEligible == true || contract.PackageDigests is { Length: > 0 }
            ? contract.DefinitionDigests is { Count: > 0 }
            : contract.StaticGraphRestoreEligible);
        if (!eligible || OperatingSystem.IsWindows() || contract.Restore is not null ||
            contract.EntryProperties?.Count > 0 || contract.ToolProperties?.Count > 0)
        {
            throw new InvalidDataException("Portable Restore requires synchronized SDK projects");
        }
    }

    private static string[] PackageFiles(string source, IEnumerable<string> directories) =>
        directories.SelectMany(directory => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            .Select(file => RelativePathComponents.LogicalRelative(source, file)).Order(StringComparer.Ordinal).ToArray();

    private static void TransferPackages(string[] files, string source, string destination,
        Action<string, string> relocate, InputLinks? links = null)
    {
        foreach (var relative in files)
        {
            var file = Path.Combine(source, relative);
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (relative.Split('/') is [".nuget", _, _, ".nupkg.metadata"])
            {
                relocate(file, target);
            }
            else if (links is not null && ContractFiles.IsReadOnlyMode(file))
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
        }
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

    private static IEnumerable<(string Local, string Portable)> ProjectAssets(GraphContract contract, ContractFiles files, string assets)
    {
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
                yield return (local, Path.Combine(assets, Path.GetRelativePath(files.Root, local)));
            }
        }
    }

    private sealed class RestorePaths(string root, string sdk)
    {
        private static string Encode(string path, string source) =>
            source.EndsWith(".json", StringComparison.Ordinal) || source.EndsWith(".nupkg.metadata", StringComparison.Ordinal)
                ? JsonEncodedText.Encode(path, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString()
                : SecurityElement.Escape(path)!;

        internal void Capture(string source, string destination)
        {
            var text = File.ReadAllText(source);
            if (text.Contains(Workspace, StringComparison.Ordinal) || text.Contains(Sdk, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Reserved restore placeholder in " + source);
            }
            var encodedRoot = Encode(root, source);
            var encodedSdk = Encode(sdk, source);
            Write(destination, encodedSdk.Length >= encodedRoot.Length
                ? text.Replace(encodedSdk, Sdk).Replace(encodedRoot, Workspace)
                : text.Replace(encodedRoot, Workspace).Replace(encodedSdk, Sdk));
        }

        internal void Apply(string source, string destination) =>
            Write(destination, File.ReadAllText(source).Replace(Workspace, Encode(root, source)).Replace(Sdk, Encode(sdk, source)));

        private static void Write(string destination, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var writer = new StreamWriter(File.Open(destination, FileMode.CreateNew, FileAccess.Write));
            writer.Write(text);
        }
    }
}
