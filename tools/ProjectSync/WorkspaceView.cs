using System.Text.Json;
using System.Text.Json.Serialization;

namespace RulesMSBuild.ProjectSync;

internal sealed record SyncInput(string Path, string Label, string Runfile, bool Directory = false, bool BuildOnly = false);
internal sealed record SyncPackage(string Id, string Version, string Runfile, bool Archive = false);
internal sealed record SyncBinding(string Label, string Property, string[] Runfiles, string Entry, bool Closure = false);
internal sealed record SyncPackageLock(string Label, string[] Packages);
internal sealed record SyncInputs(SyncInput[] Inputs, SyncPackage[] Packages, string? PackageLock, SyncBinding[]? Bindings = null, SyncPackageLock[]? PackageLocks = null);

// A local evaluation view only. No MSBuild targets execute here; normal builds
// consume producer labels and the same logical paths, never this temporary root.
internal sealed class WorkspaceView : IDisposable
{
    private readonly EnvironmentScope environment = new();
    private readonly string? temporary;
    private readonly Dictionary<string, (string Archive, string? Directory)> packageSources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Label, HashSet<string> Packages)> packageLocks = new(StringComparer.Ordinal);
    private readonly HashSet<string> visiblePackages = new(StringComparer.Ordinal);
    internal string? DefaultPackageLock
    {
        get;
    }
    private readonly Dictionary<string, (string Property, string Value)> bindings = new(StringComparer.Ordinal);
    internal Dictionary<string, string> GraphToolProperties { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal List<string> GraphBindingLabels { get; } = [];
    internal bool HasIncompleteGraphBindings => bindings.Count != GraphBindingLabels.Count;
    internal bool IsPackageBuildWorkspace
    {
        get;
    }
    internal string Root
    {
        get;
    }
    internal string? PackageLock
    {
        get; private set;
    }
    internal Dictionary<string, string> Labels { get; } = new(StringComparer.Ordinal);
    private readonly HashSet<string> evaluationOnly = new(StringComparer.Ordinal);
    private readonly HashSet<string> buildInputs = new(StringComparer.Ordinal);
    internal bool HasBuildInputs
    {
        get; private set;
    }
    internal string[] BuildInputs => buildInputs.Order(StringComparer.Ordinal).ToArray();
    private readonly Dictionary<string, string> producerRoots = new(StringComparer.Ordinal);
    internal Dictionary<string, InputTreeContract> InputTrees { get; } = new(StringComparer.Ordinal);

    private WorkspaceView(string root, string? temporary, string? packageLock, bool isPackageBuildWorkspace = false)
    {
        Root = root;
        this.temporary = temporary;
        DefaultPackageLock = packageLock;
        IsPackageBuildWorkspace = isPackageBuildWorkspace;
    }

    internal static string PhysicalPath(string path) => ShortDirectory.PhysicalPath(path);

    internal static string Safe(string path)
    {
        if (!RelativePathComponents.IsSafeRelative(path))
        {
            throw new InvalidDataException("Expected a safe relative input path: " + path);
        }
        return path;
    }

    internal static WorkspaceView Create(
        string root,
        string? manifest,
        string? runfiles,
        bool packageBuild = false,
        bool inPlacePackageBuild = false)
    {
        if (manifest is null)
        {
            return new WorkspaceView(root, null, null);
        }
        if (runfiles is null)
        {
            throw new InvalidDataException("--inputs requires --runfiles");
        }
        var resolver = new Runfiles(runfiles);
        var inputs = JsonSerializer.Deserialize<SyncInputs>(File.ReadAllText(manifest), new JsonSerializerOptions { PropertyNameCaseInsensitive = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow }) ?? throw new InvalidDataException("Empty sync input manifest");
        return CreateBound(root, inputs, resolver, packageBuild, inPlacePackageBuild);
    }

    internal static WorkspaceView CreateBound(
        string root,
        SyncInputs inputs,
        Runfiles resolver,
        bool packageBuild = false,
        bool inPlacePackageBuild = false)
    {
        var stagingRoot = inPlacePackageBuild
            ? root
            : PhysicalPath(Directory.CreateTempSubdirectory("msbuild-sync-").FullName);
        var ownedTemporary = inPlacePackageBuild ? null : stagingRoot;
        var view = new WorkspaceView(stagingRoot, ownedTemporary, inputs.PackageLock, isPackageBuildWorkspace: packageBuild);
        try
        {
            var configName = Directory.EnumerateFiles(root).Select(Path.GetFileName)
                .FirstOrDefault(name => name!.Equals("NuGet.Config", StringComparison.OrdinalIgnoreCase)) ?? "NuGet.Config";
            var hadAuthoredConfig = File.Exists(Path.Combine(root, configName));
            if (!inPlacePackageBuild)
            {
                CopyWorkspaceEntries(
                    root,
                    stagingRoot,
                    copyFiles: packageBuild,
                    skipGeneratedFiles: packageBuild,
                    skipNuGetConfig: true,
                    exemptGraphTools: packageBuild,
                    symlinkError: packageBuild
                        ? "Graph sync directory symlink requires an explicit input: "
                        : "Directory symlink requires explicit sync inputs: ");
            }
            var createdDirs = new HashSet<string>(StringComparer.Ordinal) { stagingRoot };
            foreach (var input in inputs.Inputs)
            {
                view.HasBuildInputs |= input.BuildOnly;
                var path = Safe(input.Path);
                if (path.Split('/').Any(p => p is ".git" or ".nuget") || !view.producerRoots.TryAdd(input.Label, path))
                {
                    throw new InvalidDataException("Duplicate or reserved sync input: " + path);
                }
                var source = resolver.Resolve(input.Runfile);
                var destination = Path.Combine(stagingRoot, path);
                if ((!inPlacePackageBuild && Path.Exists(Path.Combine(root, path))) || Path.Exists(destination) || (input.Directory ? !Directory.Exists(source) : !File.Exists(source)))
                {
                    throw new InvalidDataException("Missing producer or colliding source input: " + path);
                }
                if (input.Directory)
                {
                    source = PhysicalPath(source);
                    var treeFiles = new List<string>();
                    var treeDirectories = new List<string>();
                    foreach (var (file, isDirectory) in ProducerEntries(source))
                    {
                        var relative = Safe(path + "/" + Path.GetRelativePath(source, file).Replace('\\', '/'));
                        if (relative.Split('/').Any(p => p is ".git" or ".nuget") || !view.Labels.TryAdd(relative, input.Label))
                        {
                            throw new InvalidDataException("Duplicate or reserved sync input: " + relative);
                        }
                        var target = Path.Combine(stagingRoot, relative);
                        if (isDirectory)
                        {
                            if (createdDirs.Add(target))
                            {
                                Directory.CreateDirectory(target);
                            }
                            treeDirectories.Add(relative);
                        }
                        else
                        {
                            var parent = Path.GetDirectoryName(target)!;
                            if (createdDirs.Add(parent))
                            {
                                Directory.CreateDirectory(parent);
                            }
                            SyncFiles.Copy(file, target, ensureDirectory: false);
                            treeFiles.Add(relative);
                            if (input.BuildOnly)
                            {
                                view.buildInputs.Add(relative);
                            }
                        }
                    }
                    if (createdDirs.Add(destination))
                    {
                        Directory.CreateDirectory(destination);
                    }
                    view.InputTrees.Add(path, new InputTreeContract(
                        treeFiles.Order(StringComparer.Ordinal).ToArray(),
                        treeDirectories.Order(StringComparer.Ordinal).ToArray()));
                }
                else
                {
                    if (!view.Labels.TryAdd(path, input.Label))
                    {
                        throw new InvalidDataException("Duplicate sync input: " + path);
                    }
                    var parent = Path.GetDirectoryName(destination)!;
                    if (createdDirs.Add(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }
                    if (packageBuild)
                    {
                        SyncFiles.Copy(source, destination, ensureDirectory: false);
                    }
                    else
                    {
                        File.CreateSymbolicLink(destination, source);
                    }
                    if (input.BuildOnly)
                    {
                        view.buildInputs.Add(path);
                    }
                }
            }
            foreach (var binding in inputs.Bindings ?? [])
            {
                if (binding.Closure)
                {
                    System.Xml.XmlConvert.VerifyNCName(binding.Property);
                    var relative = ".graph-tools/" + view.GraphBindingLabels.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (binding.Runfiles.Length != 1 || !view.GraphToolProperties.TryAdd(binding.Property, relative + "/" + Safe(binding.Entry)))
                    {
                        throw new InvalidDataException("Duplicate or ambiguous graph tool binding: " + binding.Property);
                    }
                    var source = resolver.Resolve(binding.Runfiles[0]);
                    foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                    {
                        var destination = Path.Combine(stagingRoot, relative, Safe(RelativePathComponents.LogicalRelative(source, file)));
                        var parent = Path.GetDirectoryName(destination)!;
                        if (createdDirs.Add(parent))
                        {
                            Directory.CreateDirectory(parent);
                        }
                        SyncFiles.Copy(file, destination, ensureDirectory: false);
                    }
                    view.GraphBindingLabels.Add(binding.Label);
                }
                string? BindingPath(string path)
                {
                    try
                    {
                        return resolver.Resolve(Safe(path) + "/" + Safe(binding.Entry));
                    }
                    catch (FileNotFoundException)
                    {
                        return null;
                    }
                }
                var paths = binding.Runfiles.Select(BindingPath).OfType<string>().Where(File.Exists).ToArray();
                if (paths.Length != 1 || !view.bindings.TryAdd(LabelKey(binding.Label), (binding.Property, paths[0])))
                {
                    throw new InvalidDataException("Ambiguous or missing evaluation tool: " + binding.Label);
                }
            }
            var packageRoot = Path.Combine(stagingRoot, ".nuget", "packages");
            if (!packageBuild)
            {
                Directory.CreateDirectory(packageRoot);
            }
            foreach (var package in inputs.Packages)
            {
                var identity = Safe(package.Id.ToLowerInvariant() + "/" + package.Version.ToLowerInvariant());
                var source = resolver.Resolve(package.Runfile);
                var name = identity.Replace('/', '.') + ".nupkg";
                var archive = package.Archive ? source : Path.Combine(source, name);
                var present = package.Archive ? File.Exists(source) && Path.GetFileName(source) == name : Directory.Exists(source);
                if (!present || !view.packageSources.TryAdd(identity, (archive, package.Archive ? null : source)))
                {
                    throw new InvalidDataException("Missing or conflicting SDK package: " + identity);
                }
            }
            foreach (var packageLock in inputs.PackageLocks ?? (inputs.PackageLock is null ? [] : new[] { new SyncPackageLock(inputs.PackageLock, view.packageSources.Keys.ToArray()) }))
            {
                var members = packageLock.Packages.Select(p => Safe(p.ToLowerInvariant())).ToHashSet(StringComparer.Ordinal);
                if (members.Any(p => !view.packageSources.ContainsKey(p)) || !view.packageLocks.TryAdd(LabelKey(packageLock.Label), (packageLock.Label, members)))
                {
                    throw new InvalidDataException("Missing or conflicting sync package lock: " + packageLock.Label);
                }
            }
            view.SelectPackageLock(inputs.PackageLock);
            // A missing SDK must not fall back to a user's feeds/cache.
            if (!hadAuthoredConfig)
            {
                view.evaluationOnly.Add(configName);
            }
            var config = Path.Combine(stagingRoot, configName);
            File.Delete(config);
            File.WriteAllText(config, MSBuildPolicy.OfflineNuGetConfigXml);
            if (!packageBuild)
            {
                view.environment.Set("NUGET_PACKAGES", packageRoot);
                view.environment.Set("NUGET_HTTP_CACHE_PATH", Path.Combine(stagingRoot, ".http"));
            }
            return view;
        }
        catch
        {
            view.Dispose();
            throw;
        }
    }

    internal HashSet<string> GraphPackageIdentities(bool allowBuildAssets = false)
    {
        var identities = DefaultPackageLock is null ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) :
            packageLocks[LabelKey(DefaultPackageLock)].Packages.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (allowBuildAssets)
        {
            return identities;
        }
        // Without disposable Restore, reject packages that need build logic.
        foreach (var identity in identities)
        {
            var source = packageSources[identity].Directory ?? throw new InvalidDataException("Archive inputs require offline Restore");
            if (Directory.EnumerateDirectories(source).Any(path => new[] { "build", "buildTransitive", "buildMultiTargeting", "content", "contentFiles" }
                .Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException("Graph sync package " + identity + " contains build/content assets; review the package inputs and set package_build = True for offline graph sync");
            }
        }
        return identities;
    }

    internal string[] GraphPackageDigests() =>
        GraphPackageArchives().Select(FileDigests.Sha256Lower).Order(StringComparer.Ordinal).ToArray();

    internal IEnumerable<string> GraphPackageArchives() => GraphPackageIdentities(true).Select(identity => packageSources[identity].Archive);

    internal void SelectPackageLock(string? label)
    {
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        string? selected = null;
        if (label is not null)
        {
            if (!packageLocks.TryGetValue(LabelKey(label), out var packageLock))
            {
                throw new InvalidDataException("packageLock must be a declared sync package lock: " + label);
            }
            wanted = packageLock.Packages;
            selected = packageLock.Label;
        }
        if (IsPackageBuildWorkspace)
        {
            PackageLock = selected;
            return;
        }
        var packageRoot = Path.Combine(Root, ".nuget", "packages");
        foreach (var identity in visiblePackages.Except(wanted, StringComparer.Ordinal).ToArray())
        {
            var path = Path.Combine(packageRoot, identity);
            Directory.Delete(path);
            var parent = Path.GetDirectoryName(path)!;
            if (!Directory.EnumerateFileSystemEntries(parent).Any())
            {
                Directory.Delete(parent);
            }
            visiblePackages.Remove(identity);
        }
        foreach (var identity in wanted.Except(visiblePackages, StringComparer.Ordinal))
        {
            if (packageSources[identity].Directory is not { } source)
            {
                continue;
            }
            var path = Path.Combine(packageRoot, identity);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            Directory.CreateSymbolicLink(path, source);
            visiblePackages.Add(identity);
        }
        PackageLock = selected;
    }

    internal static void CopyWorkspaceEntries(
        string source,
        string destination,
        bool copyFiles,
        bool skipGeneratedFiles,
        bool skipNuGetConfig,
        bool exemptGraphTools,
        string symlinkError,
        bool top = true,
        bool inToolTree = false)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            var name = Path.GetFileName(entry);
            var attributes = File.GetAttributes(entry);
            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            if (!inToolTree)
            {
                if (MSBuildPolicy.IsIgnoredWorkspaceEntry(name, isDirectory, includeGeneratedToolDirs: skipGeneratedFiles))
                {
                    continue;
                }
                if (skipGeneratedFiles && top && name is (GraphStarlarkEmitter.ContractName or GraphStarlarkEmitter.BuildName))
                {
                    continue;
                }
                if (skipNuGetConfig && name.Equals("NuGet.Config", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }
            // Bazel source files may be links, but never traverse directory or dangling links.
            if ((attributes & FileAttributes.ReparsePoint) != 0 &&
                (isDirectory || File.ResolveLinkTarget(entry, returnFinalTarget: true) is not { Exists: true }))
            {
                throw new InvalidDataException(symlinkError + entry);
            }
            var target = Path.Combine(destination, name);
            if (isDirectory)
            {
                Directory.CreateDirectory(target);
                // Tool closures are already staged declared inputs. Their bin/obj
                // directories are inputs, unlike authored project outputs.
                CopyWorkspaceEntries(
                    entry,
                    target,
                    copyFiles,
                    skipGeneratedFiles,
                    skipNuGetConfig,
                    exemptGraphTools,
                    symlinkError,
                    top: false,
                    inToolTree: inToolTree || (exemptGraphTools && top && name == ".graph-tools"));
            }
            else if (copyFiles)
            {
                SyncFiles.Copy(entry, target, ensureDirectory: false);
            }
            else
            {
                File.CreateSymbolicLink(target, entry);
            }
        }
    }

    private static string LabelKey(string label) => label.StartsWith(':') ? "@@//" + label : label.StartsWith("//", StringComparison.Ordinal) ? "@@" + label : label;
    internal bool IsPackage(string path) => path.StartsWith(Path.Combine(Root, ".nuget", "packages") + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    internal bool IsEvaluationOnly(string relative) => evaluationOnly.Contains(relative);
    internal IEnumerable<string> ProducerRoots => producerRoots.Values;
    internal Dictionary<string, string> Bindings(IEnumerable<string> paths) => paths
        .SelectMany(path => Labels.TryGetValue(path, out var label) ? new[] { label } : producerRoots.Where(pair => pair.Value == path || path.StartsWith(pair.Value + "/", StringComparison.Ordinal)).Select(pair => pair.Key))
        .Distinct(StringComparer.Ordinal).ToDictionary(label => label, label => producerRoots[label], StringComparer.Ordinal);

    private static IEnumerable<(string Path, bool IsDirectory)> ProducerEntries(string root) =>
        NoLinkTree.Entries(root, "Producer tree symlinks are unsupported: ", ordered: true);

    public void Dispose()
    {
        environment.Dispose();
        if (temporary is not null)
        {
            Directory.Delete(temporary, true);
        }
    }
}
