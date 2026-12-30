using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RulesMSBuild.GraphBuild;

// Preparation is opt-in: its authored input/output lists are a complete Restore
// contract, independent of the compiler's source inputs. Paths stay explicit.
internal sealed record RestoredInputs(GraphContract Contract, string SdkDigest, Dictionary<string, string> Digests, Dictionary<string, int> PackageModes);

internal static class PreparedRestore
{
    private const int Version = 2;
    private const int PermissionMask = 0x1FF;
    private const int WriteMask = 0x92;
    private static readonly JsonSerializerOptions CacheJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private sealed record PreparedFile(string Digest, int Mode);
    private sealed record RestoreManifest(int Version, string Key, string SdkDigest, Dictionary<string, PreparedFile> Files);

    private static bool Package(string path) => path.StartsWith(".nuget/", StringComparison.Ordinal);

    private static bool PackagePayload(string path) => Package(path) && !path.EndsWith("/.nupkg.metadata", StringComparison.Ordinal);

    private static readonly Lazy<string> AssemblyDigest = new(() => ContractFiles.Digest(typeof(PreparedRestore).Assembly.Location));

    private static string ResolveSdkDigest(GraphContract contract, string sdk, bool trustedSdk) =>
        trustedSdk
            ? "bazel-sdk:" + contract.SdkVersion
            : ContractFiles.TreeDigest(sdk, parallelism: 4);

    internal static void Create(
        GraphContract contract,
        string root,
        string sdk,
        string destination,
        bool singleNode,
        IReadOnlyDictionary<string, string>? verifiedDigests = null, bool trustedSdk = false)
    {
        var files = new ContractFiles(root, sdk);
        Validate(contract, files);
        // Build-only bytes are deliberately absent from the Restore action. Keep
        // file membership for Exists/globs without supplying compiler contents.
        foreach (var path in contract.Restore!.BuildInputs ?? [])
        {
            var destinationPath = files.Resolve(path);
            if (Path.Exists(destinationPath))
            {
                throw new InvalidDataException("Restore requires absent build-only content: " + path);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            File.WriteAllBytes(destinationPath, []);
        }
        foreach (var directory in (contract.InputTrees ?? []).Values.SelectMany(tree => tree.Directories))
        {
            Directory.CreateDirectory(files.Resolve(directory));
        }
        GraphTrees.Verify(contract, files);
        var sdkDigest = ResolveSdkDigest(contract, sdk, trustedSdk);
        if (contract.Restore!.Outputs.Any(path => File.Exists(files.Resolve(path))) ||
            (Directory.Exists(Path.Combine(root, ".nuget")) && Directory.EnumerateFileSystemEntries(Path.Combine(root, ".nuget")).Any()))
        {
            throw new InvalidDataException("Restore preparation requires absent outputs and an empty package directory");
        }
        var initialRelatives = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => RelativePathComponents.LogicalRelative(root, path))
            .ToArray();
        var initialResolved = files.ResolveInputs(initialRelatives, allowInputLinks: false);
        var originalConcurrent = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var packageContentDigests = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        RunParallel(initialResolved, pair =>
        {
            var (relative, fullPath) = pair;
            var isTopLevelPackage = relative.StartsWith(".package-source/", StringComparison.Ordinal) &&
                relative.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase) &&
                relative.IndexOf('/', ".package-source/".Length) < 0;
            if (!isTopLevelPackage && verifiedDigests is not null && verifiedDigests.TryGetValue(relative, out var known))
            {
                originalConcurrent[relative] = known;
                return;
            }
            var contentDigest = ContractFiles.Digest(fullPath);
            if (isTopLevelPackage)
            {
                packageContentDigests[fullPath] = contentDigest;
            }
            originalConcurrent[relative] = ContractFiles.InputDigest(contentDigest, ContractFiles.UnixMode(fullPath));
        });
        var original = new Dictionary<string, string>(originalConcurrent, StringComparer.Ordinal);
        var key = Key(contract, files, sdkDigest, knownDigests: original);
        Restore.Run(contract, root, sdk, singleNode, packageContentDigests: packageContentDigests);
        var allPostFiles = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => RelativePathComponents.LogicalRelative(root, path))
            .ToArray();
        var nugetFiles = allPostFiles.Where(Package);
        var generated = contract.Restore!.Outputs.Append(".package-source/NuGet.Config").Concat(nugetFiles)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var allowed = generated.ToHashSet(StringComparer.Ordinal);
        foreach (var path in allPostFiles)
        {
            if (!original.ContainsKey(path) && !allowed.Contains(path) && path != ".package-source/NuGet.Config")
            {
                throw new InvalidDataException("Undeclared Restore output: " + path);
            }
        }
        var postOriginalResolved = files.ResolveInputs(original.Keys, allowInputLinks: false);
        RunParallel(original, pair =>
        {
            var (path, digest) = pair;
            if (path != ".package-source/NuGet.Config" && ContractFiles.InputDigest(postOriginalResolved[path]) != digest)
            {
                throw new InvalidDataException("Restore modified a workspace input: " + path);
            }
        });
        var verifiedPostDigests = original.Where(pair => pair.Key != ".package-source/NuGet.Config")
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (Key(contract, files, sdkDigest, knownDigests: verifiedPostDigests) != key)
        {
            throw new InvalidDataException("Restore modified its declared inputs");
        }
        if (Directory.Exists(destination))
        {
            throw new InvalidDataException("Prepared Restore output must be absent: " + destination);
        }
        var staging = destination + ".staging-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(staging);
            var generatedResolved = files.ResolveInputs(generated, allowInputLinks: false);
            var paths = new RestorePaths(files.Root, files.Sdk);
            var records = new Dictionary<string, PreparedFile>(StringComparer.Ordinal);
            foreach (var relative in generated)
            {
                var source = generatedResolved[relative];
                if (!File.Exists(source))
                {
                    throw new InvalidDataException("Missing declared Restore output: " + relative);
                }
                var target = Path.Combine(staging, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var mode = ContractFiles.UnixMode(source);
                if ((mode & ~PermissionMask) != 0)
                {
                    throw new InvalidDataException("Invalid prepared Restore file mode: " + relative);
                }
                if (Package(relative))
                {
                    mode &= ~WriteMask;
                }
                if (PackagePayload(relative))
                {
                    records.Add(relative, new(FileDigests.CopyAndSha256Lower(source, target, mode), mode));
                }
                else
                {
                    // NuGet's no-op hash covers the local, absolute-path restore
                    // graph. Invalidate that memo, retaining status and diagnostics.
                    if (Path.GetFileName(source) == "project.nuget.cache" &&
                        JsonNode.Parse(File.ReadAllText(source)) is JsonObject cache && cache.ContainsKey("dgSpecHash"))
                    {
                        cache["dgSpecHash"] = "";
                        File.WriteAllText(source, cache.ToJsonString(CacheJson));
                    }
                    paths.Capture(source, target);
                    records.Add(relative, new(ContractFiles.Digest(target), mode));
                }
            }
            File.WriteAllText(Path.Combine(staging, "manifest.json"), JsonSerializer.Serialize(new RestoreManifest(Version, key, sdkDigest, records)));
            Directory.Move(staging, destination);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }
        }
    }

    internal static RestoredInputs Apply(
        GraphContract contract,
        string root,
        string sdk,
        string source,
        InputLinks links,
        IReadOnlyDictionary<string, string>? verifiedDigests = null, bool trustedSdk = false)
    {
        var files = new ContractFiles(root, sdk);
        Validate(contract, files);
        var manifest = JsonSerializer.Deserialize<RestoreManifest>(File.ReadAllText(Path.Combine(source, "manifest.json")))
            ?? throw new InvalidDataException("Missing prepared Restore manifest");
        var sdkDigest = ResolveSdkDigest(contract, sdk, trustedSdk);
        var restoreInputDigests = new Dictionary<string, string>(StringComparer.Ordinal);
        var key = Key(contract, files, sdkDigest, knownDigests: verifiedDigests, computedRestoreInputDigests: restoreInputDigests);
        if (manifest.Version != Version || manifest.SdkDigest != sdkDigest || manifest.Key != key)
        {
            throw new InvalidDataException("Prepared Restore inputs changed; rebuild preparation (" +
                (manifest.SdkDigest != sdkDigest ? "SDK bytes" : "contract, inputs or runner") + ")");
        }
        if (contract.Restore!.Outputs.Any(path => !manifest.Files.ContainsKey(path)))
        {
            throw new InvalidDataException("Prepared Restore is missing a declared output");
        }
        var paths = new RestorePaths(files.Root, files.Sdk);
        var packageModes = new Dictionary<string, int>(StringComparer.Ordinal);
        var prepared = new ContractFiles(source, sdk);
        var allowed = contract.Restore.Outputs.Append(".package-source/NuGet.Config").ToHashSet(StringComparer.Ordinal);
        var digests = new Dictionary<string, string>(restoreInputDigests, StringComparer.Ordinal);
        var sources = prepared.ResolveInputs(manifest.Files.Keys);
        var destinations = files.ResolveInputs(manifest.Files.Keys);
        // Verify the portable payloads before exposing any relocated inputs.
        var staging = Path.Combine(files.Root, ".restore-" + Guid.NewGuid().ToString("N"));
        var staged = new ConcurrentDictionary<string, (string Path, string Digest, int Mode)>(StringComparer.Ordinal);
        Directory.CreateDirectory(staging);
        try
        {
            RunParallel(manifest.Files, pair =>
            {
                var (relative, record) = pair;
                var path = sources[relative];
                var destination = destinations[relative];
                if ((!allowed.Contains(relative) && !Package(relative)) ||
                    (record.Mode & ~PermissionMask) != 0 || (Package(relative) && (record.Mode & WriteMask) != 0) ||
                    ContractFiles.Digest(path) != record.Digest)
                {
                    throw new InvalidDataException("Invalid prepared Restore file: " + relative);
                }
                if (Directory.Exists(destination))
                {
                    throw new InvalidDataException("Prepared Restore conflicts with existing workspace directory: " + relative);
                }
                var temporary = Path.Combine(staging, Guid.NewGuid().ToString("N"));
                var mode = record.Mode;
                string digest;
                if (PackagePayload(relative) && !OperatingSystem.IsWindows())
                {
                    // Bazel can normalize every tree artifact leaf to 0555. Never
                    // chmod an input. Retain and recheck the actual read-only mode.
                    mode = ContractFiles.UnixMode(path);
                    if (mode != record.Mode && mode != (PermissionMask & ~WriteMask))
                    {
                        throw new InvalidDataException("Invalid prepared package mode: " + relative);
                    }
                    File.CreateSymbolicLink(temporary, path);
                    digest = record.Digest;
                }
                else
                {
                    if (PackagePayload(relative))
                    {
                        File.Copy(path, temporary);
                    }
                    else
                    {
                        paths.Apply(path, temporary);
                    }
                    if (!OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(temporary, (UnixFileMode)mode);
                    }
                    digest = ContractFiles.Digest(temporary);
                }
                var inputDigest = ContractFiles.InputDigest(digest, mode);
                if (Path.Exists(destination) && (Package(relative) || ContractFiles.InputDigest(destination) != inputDigest))
                {
                    throw new InvalidDataException("Prepared Restore conflicts with existing workspace file: " + relative);
                }
                staged[relative] = (temporary, inputDigest, mode);
            });
            foreach (var relative in manifest.Files.Keys)
            {
                var (temporary, digest, mode) = staged[relative];
                var destination = destinations[relative];
                if (!Path.Exists(destination))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Move(temporary, destination);
                }
                if (Package(relative))
                {
                    packageModes.Add(relative, mode);
                    if (PackagePayload(relative) && !OperatingSystem.IsWindows())
                    {
                        links.Add(relative, sources[relative]);
                    }
                }
                digests[relative] = digest;
            }
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
        return new(contract with
        {
            SharedInputs = contract.SharedInputs.Concat(packageModes.Keys).Distinct().ToArray()
        }, sdkDigest, digests, packageModes);
    }

    private static void Validate(GraphContract contract, ContractFiles files)
    {
        if (contract.Restore is null || contract.Restore.Inputs.Length == 0 || contract.Restore.Outputs.Length == 0)
        {
            throw new InvalidDataException("Prepared Restore requires explicit complete input and output lists");
        }
        var inputs = contract.Restore.Inputs.ToHashSet(StringComparer.Ordinal);
        var buildInputs = (contract.Restore.BuildInputs ?? []).ToHashSet(StringComparer.Ordinal);
        if (contract.Restore.BuildInputs is not null)
        {
            contract.RequireVersion(13, "Build-only Restore inputs");
        }
        if ((contract.Restore.BuildInputs?.Length ?? 0) != buildInputs.Count ||
            buildInputs.Any(path => path.Split('/')[0] is ".package-source" or ".graph-tools" or ".nuget" || !contract.SharedInputs.Contains(path, StringComparer.Ordinal) || inputs.Contains(path) ||
            (contract.DefinitionDigests ?? []).ContainsKey(path) || contract.Projects.ContainsKey(path) ||
            (contract.InputDirectories ?? []).Contains(path, StringComparer.Ordinal)))
        {
            throw new InvalidDataException("Build-only Restore inputs must be distinct shared files, not definitions, directories or Restore inputs");
        }
        if ((contract.DefinitionDigests ?? []).Keys.Concat(contract.SharedInputs.Except(buildInputs)).Concat(contract.Projects.Keys).Any(path => !inputs.Contains(path)))
        {
            throw new InvalidDataException("Restore inputs must include every project, definition and shared input");
        }
        files.ResolveInputs(contract.Restore.Inputs.Concat(contract.Restore.Outputs).Concat(buildInputs), allowInputLinks: false);
        if (contract.Restore.Outputs.Any(path => inputs.Contains(path) || buildInputs.Contains(path) || path.StartsWith(".package-source/", StringComparison.Ordinal) || path.StartsWith(".graph-tools/", StringComparison.Ordinal)))
        {
            throw new InvalidDataException("Restore outputs must not overwrite authored inputs or tools");
        }
    }

    private static string Key(
        GraphContract contract,
        ContractFiles files,
        string sdkDigest,
        IReadOnlyDictionary<string, string>? knownDigests = null,
        Dictionary<string, string>? computedRestoreInputDigests = null)
    {
        // GraphTools.Bind expanded declared tool properties to absolute paths.
        // The contract already contains the relative bindings and their file inputs.
        if (contract.ToolProperties is { Count: > 0 } tools)
        {
            contract = contract with
            {
                Properties = contract.Properties.Where(pair => !tools.ContainsKey(pair.Key)).ToDictionary()
            };
        }
        var records = new List<string> { "graph-restore-v2", sdkDigest,
            AssemblyDigest.Value, JsonSerializer.Serialize(contract) };
        var restoreInputs = contract.Restore!.Inputs.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var resolvedInputs = files.ResolveInputs(restoreInputs, allowInputLinks: false);
        var packages = Path.Combine(files.Root, ".package-source");
        var packageFiles = Directory.Exists(packages)
            ? Directory.GetFiles(packages, "*.nupkg").Order(StringComparer.Ordinal).ToArray()
            : [];

        var computedInputs = new string[restoreInputs.Length];
        var computedPackages = new string[packageFiles.Length];
        var work = new List<(bool IsPackage, int Index, string Relative, string FullPath)>();
        for (var i = 0; i < restoreInputs.Length; i++)
        {
            var relative = restoreInputs[i];
            if (knownDigests is not null && knownDigests.TryGetValue(relative, out var digest))
            {
                computedInputs[i] = digest;
            }
            else
            {
                work.Add((false, i, relative, resolvedInputs[relative]));
            }
        }
        for (var i = 0; i < packageFiles.Length; i++)
        {
            var fullPath = packageFiles[i];
            var relative = ".package-source/" + Path.GetFileName(fullPath);
            if (knownDigests is not null && knownDigests.TryGetValue(relative, out var digest))
            {
                computedPackages[i] = digest;
            }
            else
            {
                work.Add((true, i, relative, fullPath));
            }
        }
        if (work.Count > 0)
        {
            RunParallel(work, item =>
            {
                var digest = ContractFiles.InputDigest(item.FullPath);
                if (item.IsPackage)
                {
                    computedPackages[item.Index] = digest;
                }
                else
                {
                    computedInputs[item.Index] = digest;
                }
            });
        }
        for (var i = 0; i < restoreInputs.Length; i++)
        {
            records.Add(restoreInputs[i] + ":" + computedInputs[i]);
            if (computedRestoreInputDigests is not null)
            {
                computedRestoreInputDigests[restoreInputs[i]] = computedInputs[i];
            }
        }
        for (var i = 0; i < packageFiles.Length; i++)
        {
            records.Add(Path.GetFileName(packageFiles[i]) + ":" + computedPackages[i]);
        }
        return ContractFiles.Hash(records);
    }

    private static void RunParallel<T>(IEnumerable<T> items, Action<T> action)
    {
        try
        {
            Parallel.ForEach(items, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 4) }, action);
        }
        catch (AggregateException error)
        {
            ExceptionDispatchInfo.Capture(error.Flatten().InnerExceptions[0]).Throw();
        }
    }
}
