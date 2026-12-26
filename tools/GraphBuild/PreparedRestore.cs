using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Text.Json;

namespace RulesMSBuild.GraphBuild;

// Preparation is opt-in: its authored input/output lists are a complete Restore
// contract, independent of the compiler's source inputs. Paths stay explicit.
internal sealed record PreparedFile(string Digest, int Mode);
internal sealed record RestoreManifest(int Version, string Key, string SdkDigest, Dictionary<string, PreparedFile> Files);
internal sealed record RestoredInputs(GraphContract Contract, string SdkDigest, Dictionary<string, string> Digests, bool ReadOnlyPackages = false);

internal static class PreparedRestore
{
    private const int AllowedUnixModeMask = 0x1FF;
    private static readonly Lazy<string> AssemblyDigest = new(() => ContractFiles.Digest(typeof(PreparedRestore).Assembly.Location));

    private static string ResolveSdkDigest(GraphContract contract, string sdk) =>
        Environment.GetEnvironmentVariable("RULES_MSBUILD_GRAPH_TRUSTED_SDK") == "1"
            ? "bazel-sdk:" + contract.SdkVersion
            : ContractFiles.TreeDigest(sdk, parallelism: 4);

    internal static void Create(
        GraphContract contract,
        string root,
        string sdk,
        string destination,
        bool singleNode,
        IReadOnlyDictionary<string, string>? verifiedDigests = null)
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
        var sdkDigest = ResolveSdkDigest(contract, sdk);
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
        var nugetFiles = allPostFiles.Where(path => path.StartsWith(".nuget/", StringComparison.Ordinal));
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
                if ((mode & ~AllowedUnixModeMask) != 0)
                {
                    throw new InvalidDataException("Invalid prepared Restore file mode: " + relative);
                }
                var digest = FileDigests.CopyAndSha256Lower(source, target, mode);
                records.Add(relative, new(digest, mode));
            }
            File.WriteAllText(Path.Combine(staging, "manifest.json"), JsonSerializer.Serialize(new RestoreManifest(1, key, sdkDigest, records)));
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

    // Bazel can normalize tree artifact permissions to 0555. Never chmod the
    // shared artifact. Stage packages only when their original modes differ.
    // Apply still verifies every digest, read-only bind and file identity.
    internal static void StagePackages(string source, string staging)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException();
        }
        var manifest = JsonSerializer.Deserialize<RestoreManifest>(File.ReadAllText(Path.Combine(source, "manifest.json")))
            ?? throw new InvalidDataException("Missing prepared Restore manifest");
        var inputs = new ContractFiles(source, source).ResolveInputs(manifest.Files.Keys.Where(ReadOnlyPackageTree.Contains));
        var stage = false;
        foreach (var (relative, path) in inputs)
        {
            var mode = manifest.Files[relative].Mode;
            if ((mode & ~AllowedUnixModeMask) != 0)
            {
                throw new InvalidDataException("Invalid prepared package mode: " + relative);
            }
            stage |= (int)File.GetUnixFileMode(path) != mode;
        }
        if (!stage)
        {
            return;
        }
        foreach (var (relative, path) in inputs)
        {
            var target = Path.Combine(staging, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(path, target);
            File.SetUnixFileMode(target, (UnixFileMode)manifest.Files[relative].Mode);
        }
    }

    internal static RestoredInputs Apply(
        GraphContract contract,
        string root,
        string sdk,
        string source,
        bool readOnlyPackages = false,
        IReadOnlyDictionary<string, string>? verifiedDigests = null)
    {
        var files = new ContractFiles(root, sdk);
        using (GraphProfile.Measure("preparedContract"))
        {
            Validate(contract, files);
        }
        RestoreManifest manifest;
        using (GraphProfile.Measure("preparedManifest"))
        {
            manifest = JsonSerializer.Deserialize<RestoreManifest>(File.ReadAllText(Path.Combine(source, "manifest.json")))
                ?? throw new InvalidDataException("Missing prepared Restore manifest");
        }
        string sdkDigest;
        using (GraphProfile.Measure("preparedSdk"))
        {
            sdkDigest = ResolveSdkDigest(contract, sdk);
        }
        var restoreInputDigests = new Dictionary<string, string>(StringComparer.Ordinal);
        string key;
        using (GraphProfile.Measure("preparedKey"))
        {
            key = Key(contract, files, sdkDigest, knownDigests: verifiedDigests, computedRestoreInputDigests: restoreInputDigests);
        }
        if (manifest.Version != 1 || manifest.SdkDigest != sdkDigest || manifest.Key != key)
        {
            throw new InvalidDataException("Prepared Restore inputs changed; rebuild preparation (" +
                (manifest.SdkDigest != sdkDigest ? "SDK bytes" : "contract, inputs or environment") + ")");
        }
        if (contract.Restore!.Outputs.Any(path => !manifest.Files.ContainsKey(path)))
        {
            throw new InvalidDataException("Prepared Restore is missing a declared output");
        }
        if (readOnlyPackages)
        {
            ReadOnlyPackageTree.RequireReadOnly(Path.Combine(source, ".nuget"));
            ReadOnlyPackageTree.RequireReadOnly(Path.Combine(root, ".nuget"));
        }
        var prepared = new ContractFiles(source, sdk);
        var allowed = contract.Restore.Outputs.Append(".package-source/NuGet.Config").ToHashSet(StringComparer.Ordinal);
        var digests = new Dictionary<string, string>(restoreInputDigests, StringComparer.Ordinal);
        Dictionary<string, string> sources;
        Dictionary<string, string> destinations;
        using (GraphProfile.Measure("preparedPaths"))
        {
            sources = prepared.ResolveInputs(manifest.Files.Keys);
            destinations = files.ResolveInputs(manifest.Files.Keys);
        }
        // Hash missing files as we copy to private staging on the destination
        // filesystem. Publish only after every payload and identity check passes.
        var staging = Path.Combine(files.Root, ".restore-" + Guid.NewGuid().ToString("N"));
        var staged = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        Directory.CreateDirectory(staging);
        try
        {
            using (GraphProfile.Measure("preparedVerification"))
            {
                RunParallel(manifest.Files, pair =>
                {
                    var (relative, record) = pair;
                    var path = sources[relative];
                    var destination = destinations[relative];
                    var mounted = readOnlyPackages && ReadOnlyPackageTree.Contains(relative);
                    using var payload = GraphProfile.Measure("preparedPayload", GraphProfile.Enabled ? new FileInfo(path).Length : 0);
                    if ((!allowed.Contains(relative) && !ReadOnlyPackageTree.Contains(relative)) ||
                        (record.Mode & ~AllowedUnixModeMask) != 0)
                    {
                        throw new InvalidDataException("Invalid prepared Restore file: " + relative);
                    }
                    string digest;
                    if (!mounted && !File.Exists(destination))
                    {
                        using var copy = GraphProfile.Measure("preparedCopy");
                        var temporary = Path.Combine(staging, Guid.NewGuid().ToString("N"));
                        digest = FileDigests.CopyAndSha256Lower(path, temporary, record.Mode);
                        staged[relative] = temporary;
                    }
                    else
                    {
                        digest = ContractFiles.Digest(path);
                    }
                    if (digest != record.Digest)
                    {
                        throw new InvalidDataException("Invalid prepared Restore file: " + relative);
                    }
                    using var identity = GraphProfile.Measure("preparedIdentity");
                    if (mounted)
                    {
                        ReadOnlyPackageTree.RequireSameFile(path, destination, record.Mode);
                    }
                    else if (!staged.ContainsKey(relative) && ContractFiles.InputDigest(destination) != ContractFiles.InputDigest(record.Digest, record.Mode))
                    {
                        throw new InvalidDataException("Prepared Restore conflicts with existing workspace file: " + relative);
                    }
                });
            }
            foreach (var (relative, record) in manifest.Files)
            {
                if (staged.TryGetValue(relative, out var temporary))
                {
                    var destination = destinations[relative];
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Move(temporary, destination);
                }
                digests[relative] = ContractFiles.InputDigest(record.Digest, record.Mode);
            }
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
        return new(contract with
        {
            SharedInputs = contract.SharedInputs.Concat(manifest.Files.Keys.Where(path => path.StartsWith(".nuget/", StringComparison.Ordinal))).Distinct().ToArray()
        }, sdkDigest, digests, readOnlyPackages);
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
        var records = new List<string> { "graph-restore-v1", files.Root, files.Sdk, sdkDigest,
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
        records.AddRange(Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .OrderBy(pair => (string)pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value));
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
