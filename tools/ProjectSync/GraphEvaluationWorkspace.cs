using System.Diagnostics;

namespace RulesMSBuild.ProjectSync;

// Package evaluation runs only in an owned copy, never through source symlinks.
internal sealed class GraphEvaluationWorkspace : IDisposable
{
    internal string Root
    {
        get;
    }
    internal Dictionary<string, string> HelperAssetsDirectories { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, string[]> HelperReferenceCaches { get; } = new(StringComparer.Ordinal);

    internal GraphEvaluationWorkspace(string source, string sdk, IEnumerable<string> entries,
        Dictionary<string, string> properties, WorkspaceView view, Dictionary<string, string>? toolProperties, GraphMappings mappings, bool singleNode)
    {
        Root = WorkspaceView.PhysicalPath(Directory.CreateTempSubdirectory("graph-sync-").FullName);
        using var profile = SyncProfile.Measure("offline-preparation");
        try
        {
            using (SyncProfile.Measure("workspace-copy"))
            {
                Copy(source, Root);
            }
            // Bound artifacts remain inputs even when their logical path contains
            // bin/obj, which ordinary authored-source copying excludes.
            foreach (var path in view.ProducerRoots.Concat(view.Labels.Keys).Distinct(StringComparer.Ordinal))
            {
                var target = Path.Combine(Root, path);
                if (Directory.Exists(Path.Combine(source, path)))
                {
                    Directory.CreateDirectory(target);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (!File.Exists(target))
                {
                    SyncFiles.Copy(Path.Combine(source, path), target);
                }
            }
            properties = new Dictionary<string, string>(properties, StringComparer.OrdinalIgnoreCase) { ["NETCoreSdkBundledVersionsProps"] = Path.Combine(sdk, "Microsoft.NETCoreSdk.BundledVersions.props") };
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
                SyncFiles.Copy(archive, destination);
            }
            var config = Path.Combine(feed, "NuGet.Config");
            File.WriteAllText(config, "<configuration><packageSources><clear/></packageSources><fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>");
            // Package SDK resolution happens before generated NuGet imports.
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", Path.Combine(Root, ".nuget"));
            using var packageSdks = RulesMSBuild.PackageSdks.Prepare(Root);
            var roots = entries.Select(WorkspaceView.Safe).ToArray();
            var start = new ProcessStartInfo(Path.Combine(sdkRoot, "dotnet")) { WorkingDirectory = Root };
            if (mappings.CppCliHelpers.Count != 0)
            {
                start.Environment[CppHelperBinding.RestorePhase] = "true";
            }
            start.Environment["DOTNET_ROOT"] = sdkRoot;
            start.Environment["DOTNET_CLI_HOME"] = Path.Combine(Root, ".cli");
            start.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
            start.Environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
            start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "false";
            start.Environment["MSBUILDUSESERVER"] = "0";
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
                var metadata = NuGetRestoreMetadata.Read(Root);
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
                var finalMetadata = NuGetRestoreMetadata.Read(Root);
                foreach (var (native, helper) in mappings.CppCliHelpers)
                {
                    helper.Verify(Root, finalMetadata);
                    var helperMetadata = finalMetadata.Single(item => RelativePathComponents.LogicalRelative(Root, item.ProjectPath) == helper.Project);
                    var directory = WorkspaceView.Safe(RelativePathComponents.LogicalRelative(Root, Path.GetDirectoryName(helperMetadata.AssetsPath)!));
                    CppCliOutputPaths.ValidateAssetsDirectory(helper.Project, directory);
                    if (finalMetadata.Any(item => item != helperMetadata && CppCliOutputPaths.Overlaps(directory,
                        RelativePathComponents.LogicalRelative(Root, Path.GetDirectoryName(item.AssetsPath)!))) ||
                        mappings.CppCliHelpers.Any(pair => pair.Key != native &&
                            CppCliOutputPaths.Overlaps(directory, Path.GetDirectoryName(pair.Value.Project)!.Replace('\\', '/'))))
                    {
                        throw new InvalidDataException("Overlapping C++/CLI helper assets directory: " + directory);
                    }
                    var outputs = CppCliOutputPaths.Outputs(helper.Project, directory).ToHashSet(StringComparer.Ordinal);
                    foreach (var output in outputs)
                    {
                        if (!File.Exists(Path.Combine(Root, output)))
                        {
                            throw new InvalidDataException("Missing C++/CLI helper Restore output: " + output);
                        }
                    }
                    var referenceCaches = NoLinkTree.Files(Path.Combine(Root, directory), "Linked C++/CLI helper Restore output: ")
                        .Where(path => CppCliOutputPaths.IsReferenceCache(helper.Project, path))
                        .Select(path => RelativePathComponents.LogicalRelative(Root, path)).Order(StringComparer.Ordinal).ToArray();
                    CppCliOutputPaths.ValidateReferenceCaches(helper.Project, directory, referenceCaches);
                    outputs.UnionWith(referenceCaches);
                    foreach (var outputRoot in new[] { Path.GetDirectoryName(helper.Project)!.Replace('\\', '/'), directory }.Distinct(StringComparer.Ordinal))
                    {
                        foreach (var output in NoLinkTree.Entries(Path.Combine(Root, outputRoot), "Linked C++/CLI helper Restore output: "))
                        {
                            var relative = RelativePathComponents.LogicalRelative(Root, output);
                            if (!Directory.Exists(output) && !outputs.Contains(relative))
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

            Dictionary<string, string> RestoreProperties(string entry)
            {
                // Restore all authored frameworks, even when Build selects one.
                var selected = GraphEntryProperties.For(entry, properties, mappings.EntryProperties);
                selected.Remove("TargetFramework");
                if (File.Exists(NuGetLocks.ForProject(Path.Combine(Root, entry))) ||
                    GraphSolutions.IsSolution(entry) && Directory.EnumerateFiles(Root, "*.lock.json", SearchOption.AllDirectories).Any(NuGetLocks.IsLockFile))
                {
                    selected["RestoreLockedMode"] = "true";
                }
                return selected;
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static void Copy(string source, string destination, bool top = true, bool tool = false)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(source))
        {
            var name = Path.GetFileName(path);
            if (!tool && (top && name is ("graph.generated.json" or "graph.generated.bzl") || name is ".git" or ".tools" or ".cache" or ".nuget" or ".package-source" or ".cli" or "bin" or "obj" || name.StartsWith("bazel-", StringComparison.Ordinal) && Directory.Exists(path)))
            {
                continue;
            }
            var target = Path.Combine(destination, name);
            if (Directory.Exists(path))
            {
                if (new DirectoryInfo(path).LinkTarget is not null)
                {
                    throw new InvalidDataException("Graph sync directory symlink requires an explicit input: " + path);
                }
                Directory.CreateDirectory(target);
                // Tool closures are already staged declared inputs. Their bin/obj
                // directories are inputs, unlike authored project outputs.
                Copy(path, target, false, tool || top && name == ".graph-tools");
            }
            else
            {
                SyncFiles.Copy(path, target);
            }
        }
    }

    public void Dispose()
    {
        Directory.Delete(Root, true);
    }
}
