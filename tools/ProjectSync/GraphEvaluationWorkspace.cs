namespace RulesMSBuild.ProjectSync;

// Package evaluation runs only in an owned copy, never through source symlinks.
internal sealed class GraphEvaluationWorkspace : IDisposable
{
    private readonly bool ownedRoot;

    internal string Root
    {
        get;
    }
    internal Dictionary<string, string> HelperAssetsDirectories { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, string[]> HelperReferenceCaches { get; } = new(StringComparer.Ordinal);

    internal GraphEvaluationWorkspace(string source, string sdk, IEnumerable<string> entries,
        Dictionary<string, string> properties, WorkspaceView view, Dictionary<string, string>? toolProperties, GraphMappings mappings, bool singleNode)
    {
        ownedRoot = !view.IsPackageBuildWorkspace;
        Root = ownedRoot
            ? WorkspaceView.PhysicalPath(Directory.CreateTempSubdirectory("graph-sync-").FullName)
            : source;
        using var profile = SyncProfile.Measure("offline-preparation");
        try
        {
            if (ownedRoot)
            {
                using (SyncProfile.Measure("workspace-copy"))
                {
                    WorkspaceView.CopyWorkspaceEntries(
                        source,
                        Root,
                        copyFiles: true,
                        skipGeneratedFiles: true,
                        skipNuGetConfig: false,
                        exemptGraphTools: true,
                        symlinkError: "Graph sync directory symlink requires an explicit input: ");
                }
                // Bound artifacts remain inputs even when their logical path contains
                // bin/obj, which ordinary authored-source copying excludes.
                var createdDirs = new HashSet<string>(StringComparer.Ordinal) { Root };
                foreach (var path in view.ProducerRoots.Concat(view.Labels.Keys).Distinct(StringComparer.Ordinal))
                {
                    var target = Path.Combine(Root, path);
                    if (Directory.Exists(Path.Combine(source, path)))
                    {
                        if (createdDirs.Add(target))
                        {
                            Directory.CreateDirectory(target);
                        }
                        continue;
                    }
                    var parent = Path.GetDirectoryName(target)!;
                    if (createdDirs.Add(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }
                    if (!File.Exists(target))
                    {
                        SyncFiles.Copy(Path.Combine(source, path), target, ensureDirectory: false);
                    }
                }
            }
            properties = new Dictionary<string, string>(properties, StringComparer.OrdinalIgnoreCase) { ["NETCoreSdkBundledVersionsProps"] = MSBuildPolicy.BundledVersionsProps(sdk) };
            var sdkRoot = Path.GetDirectoryName(Path.GetDirectoryName(sdk))!;
            foreach (var (name, path) in toolProperties ?? [])
            {
                GraphGenerator.ValidateToolProperty(name, properties);
                properties.Add(name, GraphEntryProperties.ToolValue(name, Path.Combine(Root, path)));
            }
            var feed = Path.Combine(Root, ".package-source");
            Directory.CreateDirectory(feed);
            foreach (var archive in view.GraphPackageArchives())
            {
                var destination = Path.Combine(feed, Path.GetFileName(archive));
                SyncFiles.Copy(archive, destination, ensureDirectory: false);
            }
            var config = Path.Combine(feed, "NuGet.Config");
            File.WriteAllText(config, MSBuildPolicy.OfflineNuGetConfigXml);
            // Package SDK resolution happens before generated NuGet imports.
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", Path.Combine(Root, ".nuget"));
            using var packageSdks = RulesMSBuild.PackageSdks.Prepare(Root);
            var roots = entries.Select(WorkspaceView.Safe).ToArray();
            var start = OfflineRestore.CreateStartInfo(sdkRoot, Root, cppRestorePhase: mappings.CppCliHelpers.Count != 0);
            start.Environment["DOTNET_ROOT"] = sdkRoot;
            start.Environment["DOTNET_CLI_HOME"] = Path.Combine(Root, ".cli");
            bool HasLockFiles() => Directory.EnumerateFiles(Root, "*.lock.json", SearchOption.AllDirectories).Any(NuGetLocks.IsLockFile);
            Dictionary<string, string> RestoreProperties(string entry) =>
                OfflineRestore.EntryProperties(Root, entry, properties, mappings.EntryProperties, bundledVersionsProps: null, HasLockFiles);
            using (SyncProfile.Measure("offline-restore"))
            {
                if (OfflineRestore.Run(start, config, feed, roots, RestoreProperties, singleNode) != 0)
                {
                    throw new InvalidDataException("Graph sync offline Restore failed for " + string.Join(", ", roots) + "; check the declared package closure");
                }
            }

            if (mappings.CppCliHelpers.Count != 0)
            {
                using var helperProfile = SyncProfile.Measure("offline-cpp-cli-restore");
                var metadataCache = new Dictionary<string, (DateTime LastWriteTimeUtc, long Length, NuGetRestoreMetadata Value)>(StringComparer.Ordinal);
                var metadata = NuGetRestoreMetadata.Read(Root, metadataCache);
                var restored = metadata.Select(item => RelativePathComponents.LogicalRelative(Root, item.ProjectPath))
                    .ToHashSet(StringComparer.Ordinal);
                var (missing, selected) = NuGetGraph.Evaluate(Root, roots, properties, mappings, restored);
                if (missing.Length != 0)
                {
                    throw new InvalidDataException("Offline Restore skipped graph projects: " + string.Join(", ", missing));
                }
                foreach (var (native, helper) in mappings.CppCliHelpers)
                {
                    helper.StageLock(Root, native);
                    selected[native]["RestoreLockedMode"] = "true";
                    selected[native]["RestorePackagesWithLockFile"] = "true";
                    selected[native]["NETCoreSdkBundledVersionsProps"] = properties["NETCoreSdkBundledVersionsProps"];
                }
                start.ArgumentList.Clear();
                if (OfflineRestore.Run(start, config, feed, selected.Keys.ToArray(), entry => selected[entry], singleNode,
                    helperTarget: entry => CppHelperBinding.Target(entry, mappings.CppCliHelpers[entry].Project)) != 0)
                {
                    throw new InvalidDataException("Graph sync offline C++/CLI helper Restore failed");
                }
                var finalMetadata = NuGetRestoreMetadata.Read(Root, metadataCache);
                foreach (var (native, helper) in mappings.CppCliHelpers)
                {
                    helper.Verify(Root, finalMetadata);
                    var helperMetadata = finalMetadata.Single(item => RelativePathComponents.LogicalRelative(Root, item.ProjectPath) == helper.Project);
                    var directory = WorkspaceView.Safe(RelativePathComponents.LogicalRelative(Root, Path.GetDirectoryName(helperMetadata.AssetsPath)!));
                    CppCliOutputPaths.ValidateAssetsDirectory(helper.Project, directory);
                    if (finalMetadata.Any(item => item != helperMetadata && CppCliOutputPaths.Overlaps(directory,
                        RelativePathComponents.LogicalRelative(Root, Path.GetDirectoryName(item.AssetsPath)!))) ||
                        mappings.CppCliHelpers.Any(pair => pair.Key != native &&
                            CppCliOutputPaths.Overlaps(directory, CppCliOutputPaths.HelperDirectory(pair.Value.Project))))
                    {
                        throw new InvalidDataException("Overlapping C++/CLI helper assets directory: " + directory);
                    }
                    var requiredOutputs = CppCliOutputPaths.Outputs(helper.Project, directory);
                    CppCliOutputPaths.VerifyRequiredOutputs(requiredOutputs, path => Path.Combine(Root, path));
                    var outputs = requiredOutputs.ToHashSet(StringComparer.Ordinal);
                    var referenceCaches = NoLinkTree.Files(Path.Combine(Root, directory), "Linked C++/CLI helper Restore output: ")
                        .Where(path => CppCliOutputPaths.IsReferenceCache(helper.Project, path))
                        .Select(path => RelativePathComponents.LogicalRelative(Root, path)).Order(StringComparer.Ordinal).ToArray();
                    CppCliOutputPaths.ValidateReferenceCaches(helper.Project, directory, referenceCaches);
                    outputs.UnionWith(referenceCaches);
                    foreach (var outputRoot in new[] { CppCliOutputPaths.HelperDirectory(helper.Project), directory }.Distinct(StringComparer.Ordinal))
                    {
                        foreach (var (output, isDirectory) in NoLinkTree.Entries(Path.Combine(Root, outputRoot), "Linked C++/CLI helper Restore output: "))
                        {
                            var relative = RelativePathComponents.LogicalRelative(Root, output);
                            if (!isDirectory && !outputs.Contains(relative))
                            {
                                throw new InvalidDataException("Undeclared C++/CLI helper Restore output: " + relative);
                            }
                        }
                    }
                    HelperAssetsDirectories.Add(native, directory);
                    HelperReferenceCaches.Add(native, referenceCaches);
                }
            }

            packageSdks?.Dispose();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (ownedRoot)
        {
            Directory.Delete(Root, true);
        }
    }
}
