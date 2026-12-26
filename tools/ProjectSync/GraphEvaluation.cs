using System.Collections.Concurrent;
using Microsoft.Build.Construction;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Graph;

namespace RulesMSBuild.ProjectSync;

internal sealed class EvaluatedGraph(
    string root,
    string sdk,
    string sdkRoot,
    string[] entries,
    bool solution,
    Dictionary<string, string> properties,
    Dictionary<string, string> evaluationProperties,
    bool packageBuild,
    bool lockedStaticRestore,
    HashSet<string> packageIdentities,
    GraphEvaluationWorkspace? restored,
    ProjectGraph graph,
    Dictionary<ProjectGraphNode, string> nodeKeys,
    ConcurrentDictionary<string, string[]> inputs,
    ConcurrentDictionary<string, string[]> fixedInputs,
    ConcurrentDictionary<string, string[]> outputs,
    ConcurrentDictionary<string, string> directoryBuildPaths,
    ConcurrentDictionary<string, byte> verifiedDirectories,
    ConcurrentDictionary<string, byte> definitions,
    ConcurrentDictionary<string, byte> evaluationProducers,
    ConcurrentDictionary<string, byte> customRestoreDocuments,
    ConcurrentDictionary<string, byte> compilerSources,
    ConcurrentDictionary<string, bool> standardNetSdkProjects,
    ProjectAssetsCache assetsCache,
    bool standardSdkRestore,
    bool plainReferences)
{
    private readonly Dictionary<ProjectGraphNode, HashSet<ProjectGraphNode>> dependencyClosure = new();

    internal string Root => root;
    internal string Sdk => sdk;
    internal string SdkRoot => sdkRoot;
    internal string[] Entries => entries;
    internal string Entry => WorkspaceView.Safe(entries[0]);
    internal bool Solution => solution;
    internal Dictionary<string, string> Properties => properties;
    internal Dictionary<string, string> EvaluationProperties => evaluationProperties;
    internal bool PackageBuild => packageBuild;
    internal bool LockedStaticRestore => lockedStaticRestore;
    internal HashSet<string> PackageIdentities => packageIdentities;
    internal GraphEvaluationWorkspace? Restored => restored;
    internal ProjectGraph Graph => graph;
    internal ConcurrentDictionary<string, string[]> Inputs => inputs;
    internal ConcurrentDictionary<string, string[]> FixedInputs => fixedInputs;
    internal ConcurrentDictionary<string, string[]> Outputs => outputs;
    internal ConcurrentDictionary<string, byte> Definitions => definitions;
    internal ConcurrentDictionary<string, byte> EvaluationProducers => evaluationProducers;
    internal ConcurrentDictionary<string, byte> CustomRestoreDocuments => customRestoreDocuments;
    internal ConcurrentDictionary<string, byte> CompilerSources => compilerSources;
    internal ProjectAssetsCache AssetsCache => assetsCache;
    internal bool StandardSdkRestore => standardSdkRestore;
    internal bool PlainReferences => plainReferences;

    internal string Key(ProjectGraphNode node) => nodeKeys[node];

    internal bool IsStandardNetSdk(ProjectGraphNode node) =>
        standardNetSdkProjects.TryGetValue(node.ProjectInstance.FullPath, out var standard) && standard;

    internal void ClearVerifiedDirectories() => verifiedDirectories.Clear();

    internal string Relative(string path) =>
        ToRelative(root, path, directoryBuildPaths, verifiedDirectories);

    internal static string ToRelative(
        string root,
        string path,
        ConcurrentDictionary<string, string> directoryBuildPaths,
        ConcurrentDictionary<string, byte> verifiedDirectories)
    {
        if (RelativePathComponents.IsDirectoryBuildProbe(path))
        {
            path = directoryBuildPaths.GetOrAdd(path, RelativePathComponents.AuthoredDirectoryBuildPath);
        }
        var full = Path.GetFullPath(path);
        var relative = WorkspaceView.Safe(RelativePathComponents.LogicalRelative(root, full));
        var parent = Path.GetDirectoryName(full);
        List<string>? uncheckedParents = null;
        while (parent is not null && !RelativePathComponents.NativeComparer.Equals(parent, root))
        {
            if (verifiedDirectories.ContainsKey(parent))
            {
                break;
            }
            if (File.Exists(Path.Combine(parent, "BUILD")) || File.Exists(Path.Combine(parent, "BUILD.bazel")))
            {
                throw new InvalidDataException("Graph sync requires a root Bazel package: " + relative);
            }
            uncheckedParents ??= [];
            uncheckedParents.Add(parent);
            parent = Path.GetDirectoryName(parent);
        }
        if (uncheckedParents is not null)
        {
            foreach (var directory in uncheckedParents)
            {
                verifiedDirectories.TryAdd(directory, 0);
            }
        }
        return relative;
    }

    internal IEnumerable<ProjectGraphNode> Dependencies(ProjectGraphNode node)
    {
        if (dependencyClosure.TryGetValue(node, out var existing))
        {
            return existing;
        }
        var seen = new HashSet<ProjectGraphNode>();
        var pending = new Stack<ProjectGraphNode>(node.ProjectReferences);
        while (pending.TryPop(out var dependency))
        {
            if (seen.Add(dependency))
            {
                foreach (var child in dependency.ProjectReferences)
                {
                    pending.Push(child);
                }
            }
        }
        dependencyClosure.Add(node, seen);
        return seen;
    }
}

internal static class GraphEvaluation
{
    internal static EvaluatedGraph Evaluate(
        ProjectCollection collection,
        SyncOptions options,
        string sdkRoot,
        bool solution,
        Dictionary<string, string> properties,
        GraphEvaluationWorkspace? restored)
    {
        var root = options.Root;
        var sdk = options.Sdk;
        var entries = options.Entries;
        var view = options.View;
        var packageBuild = options.PackageBuild;
        var mappings = options.ResolvedMappings;
        var resolveReferences = options.ResolveReferences;
        var declaredSources = options.DeclaredSources;
        var inferReferences = options.InferReferences;
        var inputs = new ConcurrentDictionary<string, string[]>();
        var fixedInputs = new ConcurrentDictionary<string, string[]>();
        var deferred = new ConcurrentDictionary<string, List<string>>();
        var outputs = new ConcurrentDictionary<string, string[]>();
        var directoryBuildPaths = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var verifiedDirectories = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var definitions = new ConcurrentDictionary<string, byte>();
        var evaluationProducers = new ConcurrentDictionary<string, byte>();
        var customRestoreDocuments = new ConcurrentDictionary<string, byte>();
        var standardNetSdkProjects = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var assetsCache = new ProjectAssetsCache();
        var standardSdkRestore = true;
        // Only an explicit global choice on a single reviewed entry can
        // change the NuGet walk used by both qualification and cached Restore.
        var lockedStaticRestore = packageBuild && resolveReferences && entries.Length == 1 &&
            declaredSources is not null && view?.DefaultPackageLock is not null &&
            mappings.Properties.TryGetValue("RestoreUseStaticGraphEvaluation", out var mode) && mode == "true";
        var plainReferences = true;
        if (solution)
        {
            definitions.TryAdd(entries[0], 0);
        }
        var compilerSources = new ConcurrentDictionary<string, byte>();
        var packageIdentities = view?.GraphPackageIdentities(packageBuild) ?? [];
        var evaluationProperties = new Dictionary<string, string>(properties)
        {
            ["ImportProjectExtensionProps"] = packageBuild ? "true" : "false",
            ["ImportProjectExtensionTargets"] = packageBuild ? "true" : "false",
            ["UseSharedCompilation"] = "false",
            // Import selected SDK facts before it initializes NetCoreSdkRoot itself.
            ["NETCoreSdkBundledVersionsProps"] = MSBuildPolicy.BundledVersionsProps(sdk),
            ["PathMap"] = root + "=/_/workspace," + sdkRoot + "=/_/sdk"
        };
        foreach (var (name, path) in view?.GraphToolProperties ?? [])
        {
            GraphGenerator.ValidateToolProperty(name, evaluationProperties);
            evaluationProperties.Add(name, GraphEntryProperties.ToolValue(name, Path.Combine(root, path)));
        }

        var helperOutputs = restored is null || restored.HelperAssetsDirectories.Count == 0
            ? null
            : restored.HelperAssetsDirectories
                .SelectMany(pair => CppCliOutputPaths.Outputs(mappings.CppCliHelpers[pair.Key].Project, pair.Value)
                    .Concat(restored.HelperReferenceCaches[pair.Key]))
                .ToHashSet(StringComparer.Ordinal);

        var sdkPrefix = sdkRoot + Path.DirectorySeparatorChar;
        var rootPrefix = root + Path.DirectorySeparatorChar;

        bool IsSdk(string path) =>
            Path.GetFullPath(path).StartsWith(sdkPrefix, StringComparison.Ordinal);

        bool IsRestored(string path)
        {
            if (!packageBuild)
            {
                return false;
            }
            var relative = RelativePathComponents.LogicalRelative(root, path);
            return relative.StartsWith(".nuget/", StringComparison.Ordinal) ||
                relative.EndsWith(".nuget.g.props", StringComparison.Ordinal) ||
                relative.EndsWith(".nuget.g.targets", StringComparison.Ordinal) ||
                helperOutputs?.Contains(relative) == true;
        }

        string Relative(string path) =>
            EvaluatedGraph.ToRelative(root, path, directoryBuildPaths, verifiedDirectories);

        bool IsBoundReference(string path) =>
            path.StartsWith(rootPrefix, StringComparison.Ordinal) &&
            view?.Labels.ContainsKey(Relative(path)) == true;

        var evaluationContext = EvaluationContext.Create(EvaluationContext.SharingPolicy.Shared);
        var graph = SyncProfile.Run("graph-evaluation", () => new ProjectGraph(
            entries.Select(path => new ProjectGraphEntryPoint(
                Path.Combine(root, WorkspaceView.Safe(path)),
                GraphEntryProperties.For(path, evaluationProperties, mappings.EntryProperties))),
            collection,
            (path, globals, projects) =>
            {
                var project = Project.FromFile(path, new ProjectOptions
                {
                    GlobalProperties = globals,
                    ProjectCollection = projects,
                    // Graph builds do not need IDE-only items from inactive conditions.
                    LoadSettings = ProjectLoadSettings.DoNotEvaluateElementsWithFalseCondition,
                    EvaluationContext = evaluationContext
                });
                var isStandardNetSdk = project.Xml.Sdk == "Microsoft.NET.Sdk";
                standardNetSdkProjects[project.FullPath] = isStandardNetSdk;
                // ProjectGraph may load several definitions concurrently. An authored
                // Restore choice or a different SDK disables inference for the graph.
                if (!isStandardNetSdk ||
                    project.GetProperty("RestoreUseStaticGraphEvaluation") is { } setting &&
                        !(setting.IsGlobalProperty && (setting.EvaluatedValue.Equals("false", StringComparison.OrdinalIgnoreCase) ||
                            lockedStaticRestore && setting.EvaluatedValue == "true")) ||
                    project.Xml.Properties.Any(property => property.Name.StartsWith("Restore", StringComparison.OrdinalIgnoreCase)) ||
                    !packageBuild && project.GetItems("PackageReference").Count != 0)
                {
                    Volatile.Write(ref standardSdkRestore, false);
                }
                if (project.Xml.Items.Any(item => item.ItemType.Equals("ProjectReference", StringComparison.OrdinalIgnoreCase) && item.Metadata.Count != 0))
                {
                    Volatile.Write(ref plainReferences, false);
                }
                var relativePath = Relative(path);
                var (traversal, cpp) = ValidateSupportedProject(project, path, relativePath, mappings, IsSdk, IsRestored, IsBoundReference);
                ValidatePackageReferences(project, relativePath, packageBuild, packageIdentities, assetsCache);
                var documents = project.Imports.Select(import => import.ImportedProject).Append(project.Xml)
                    .Where(document => !IsSdk(document.FullPath) && !IsRestored(document.FullPath))
                    .DistinctBy(document => document.FullPath).ToArray();
                var binding = mappings.ForProject(relativePath, project.GetPropertyValue("TargetFramework"));
                ValidateTraversalAndInference(project, relativePath, traversal, documents, binding, inferReferences);
                var (declared, generated) = CollectProjectInputs(
                    project, relativePath, cpp, documents, binding, mappings, root, sdkRoot, view, inferReferences,
                    Relative, IsSdk, IsRestored, IsBoundReference,
                    definitions, evaluationProducers, customRestoreDocuments, compilerSources);

                var instance = project.CreateProjectInstance();
                if (cpp && mappings.CppCliHelpers.TryGetValue(relativePath, out var helper))
                {
                    helper.ValidateNode(root, instance);
                }
                AnalyzerConfigs.Bound(project, instance, root, sdkRoot);
                var key = ConfiguredProjectKey.Create(instance);
                outputs[key] = GraphProjectKind.IsTraversal(instance) ? [] : binding.OutputFiles
                    .SelectMany(value => project.ExpandString(value).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    .Select(value => Relative(Path.GetFullPath(value.Replace('\\', '/'), root)))
                    .Distinct().Order(StringComparer.Ordinal).ToArray();
                deferred[key] = generated;
                var sortedDeclared = declared.Order(StringComparer.Ordinal).ToArray();
                inputs[key] = sortedDeclared;
                fixedInputs[key] = sortedDeclared;
                return instance;
            }));

        var nodeKeys = graph.ProjectNodes.ToDictionary(node => node, node => ConfiguredProjectKey.Create(node.ProjectInstance));
        var evaluated = new EvaluatedGraph(
            root, sdk, sdkRoot, entries, solution, properties, evaluationProperties, packageBuild, lockedStaticRestore,
            packageIdentities, restored, graph, nodeKeys, inputs, fixedInputs, outputs, directoryBuildPaths,
            verifiedDirectories, definitions, evaluationProducers, customRestoreDocuments, compilerSources,
            standardNetSdkProjects, assetsCache, standardSdkRestore, plainReferences);

        foreach (var node in graph.ProjectNodes)
        {
            var key = evaluated.Key(node);
            var files = inputs[key].ToHashSet(StringComparer.Ordinal);
            var produced = evaluated.Dependencies(node).Append(node).SelectMany(dependency =>
                outputs[evaluated.Key(dependency)].Select(path => Path.Combine(root, path))
                    .Append(dependency.ProjectInstance.GetPropertyValue("TargetPath"))).ToHashSet(StringComparer.Ordinal);
            foreach (var path in deferred[key])
            {
                // ProjectReference outputs are scheduled by MSBuild. They are
                // dependency results, never source files copied from a prior build.
                if (produced.Contains(Path.Combine(root, path)))
                {
                    continue;
                }
                if (!File.Exists(Path.Combine(root, path)))
                {
                    throw new InvalidDataException("Graph sync input does not exist and has no project producer: " + path);
                }
                files.Add(path);
            }
            inputs[key] = files.Order(StringComparer.Ordinal).ToArray();
        }
        return evaluated;
    }

    private static bool ImplicitPackageIsLocked(Project project, string id, HashSet<string> identities, ProjectAssetsCache assetsCache)
    {
        var assets = project.GetPropertyValue("ProjectAssetsFile");
        return File.Exists(assets) && assetsCache.Get(assets).HasLockedPackage(id, identities);
    }

    private static (bool Traversal, bool Cpp) ValidateSupportedProject(
        Project project,
        string path,
        string relativePath,
        GraphMappings mappings,
        Func<string, bool> isSdk,
        Func<string, bool> isRestored,
        Func<string, bool> isBoundReference)
    {
        var sdkNames = project.Xml.Sdk.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Concat(project.Xml.Children.OfType<ProjectSdkElement>().Select(reference => reference.Name))
            .Concat(project.Xml.Imports.Select(import => import.Sdk).Where(name => name.Length != 0))
            .Select(name => name.Split('/')[0]).Distinct(StringComparer.Ordinal).ToArray();
        var traversal = sdkNames.Contains("Microsoft.Build.Traversal", StringComparer.Ordinal) &&
            project.GetPropertyValue("UsingMicrosoftTraversalSdk").Equals("true", StringComparison.OrdinalIgnoreCase);
        var noTargets = sdkNames.Contains("Microsoft.Build.NoTargets", StringComparer.Ordinal) &&
            project.GetPropertyValue("UsingMicrosoftNoTargetsSdk").Equals("true", StringComparison.OrdinalIgnoreCase);
        var il = Path.GetExtension(path) == ".ilproj" && sdkNames.Contains("Microsoft.NET.Sdk.IL", StringComparer.Ordinal) &&
            project.GetPropertyValue("Language") == "IL";
        var cpp = CppHelperBinding.IsNativeProject(path);
        var cli = cpp && project.GetPropertyValue("CLRSupport") == "NetCore" && project.GetPropertyValue("ConfigurationType") == "DynamicLibrary";
        if (cpp && ((!cli && !mappings.CppCliHelpers.ContainsKey(relativePath)) ||
            project.GetPropertyValue("TargetPath").Length == 0 || !project.Targets.ContainsKey("Build")))
        {
            throw new InvalidDataException("Expected a C++/CLI NetCore dynamic library or a mapped native library with Build and TargetPath: " + relativePath);
        }
        static bool IsManagedSdk(string name) =>
            name.Equals("Microsoft.NET.Sdk", StringComparison.OrdinalIgnoreCase) ||
            name is "Microsoft.NET.Sdk.Web" or "Microsoft.NET.Sdk.Razor" or "Microsoft.NET.Sdk.Worker" or "Microsoft.NET.Sdk.BlazorWebAssembly";
        var managed = il || sdkNames.Any(IsManagedSdk);
        var supportedSdks = sdkNames.All(name => IsManagedSdk(name) ||
            name is "Microsoft.Build.Traversal" or "Microsoft.Build.NoTargets" or "Microsoft.NET.Sdk.IL" or "Microsoft.DotNet.Arcade.Sdk");
        if (!supportedSdks || (Path.GetExtension(path) == ".ilproj" && !il) || (Path.GetExtension(path) == ".proj" && !traversal && !noTargets) || (!traversal && !noTargets && !managed && !cpp) ||
            project.GetItems("Reference").Any(reference =>
            {
                var value = reference.GetMetadataValue("HintPath");
                var candidate = Path.GetFullPath((value.Length == 0 ? reference.EvaluatedInclude : value).Replace('\\', '/'), Path.GetDirectoryName(project.FullPath)!);
                if (isSdk(candidate) || isRestored(candidate) || isBoundReference(candidate))
                {
                    return false;
                }
                if (value.Length == 0 && project.GetPropertyValue("TargetFrameworkIdentifier") == ".NETFramework" &&
                    reference.EvaluatedInclude.IndexOfAny(['/', '\\', ',']) < 0)
                {
                    var frameworkRoot = project.GetPropertyValue("TargetFrameworkRootPath");
                    if (Path.IsPathRooted(frameworkRoot) && isRestored(frameworkRoot))
                    {
                        var framework = Path.Combine(frameworkRoot, ".NETFramework", project.GetPropertyValue("TargetFrameworkVersion"));
                        var profile = project.GetPropertyValue("TargetFrameworkProfile");
                        if (profile.Length != 0)
                        {
                            framework = Path.Combine(framework, "Profile", profile);
                        }
                        return !File.Exists(Path.Combine(framework, reference.EvaluatedInclude + ".dll")) &&
                            !File.Exists(Path.Combine(framework, "Facades", reference.EvaluatedInclude + ".dll"));
                    }
                }
                return true;
            }))
        {
            throw new InvalidDataException("Graph sync requires a supported .NET SDK project with SDK/package-owned or label-bound assembly references: " + relativePath + "; " +
                string.Join("; ", project.GetItems("Reference").Select(item => item.EvaluatedInclude + "=" + item.GetMetadataValue("HintPath"))));
        }
        if (project.GetPropertyValue("ArcadeSdkBuildTasksAssembly").Length != 0 &&
            new[] { "OfficialBuild", "DotNetUseShippingVersions" }.Any(name => project.GetPropertyValue(name).Equals("true", StringComparison.OrdinalIgnoreCase)) &&
            project.GetPropertyValue("OfficialBuildId").Length == 0)
        {
            throw new InvalidDataException("Arcade date-based versioning requires an explicit OfficialBuildId: " + relativePath);
        }
        return (traversal, cpp);
    }

    private static void ValidatePackageReferences(
        Project project,
        string relativePath,
        bool packageBuild,
        HashSet<string> packageIdentities,
        ProjectAssetsCache assetsCache)
    {
        foreach (var package in project.GetItems("PackageReference"))
        {
            var version = package.GetMetadataValue("VersionOverride");
            if (version.Length == 0)
            {
                version = package.GetMetadataValue("Version");
            }
            if (version.Length == 0 && project.GetPropertyValue("ManagePackageVersionsCentrally").Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                version = project.GetItems("PackageVersion").SingleOrDefault(item => item.EvaluatedInclude.Equals(package.EvaluatedInclude, StringComparison.OrdinalIgnoreCase))?.GetMetadataValue("Version") ?? "";
            }
            var identity = package.EvaluatedInclude + "/" + version;
            if (!packageIdentities.Contains(identity) && !(packageBuild && package.GetMetadataValue("IsImplicitlyDefined").Equals("true", StringComparison.OrdinalIgnoreCase) &&
                ImplicitPackageIsLocked(project, package.EvaluatedInclude, packageIdentities, assetsCache)))
            {
                throw new InvalidDataException(relativePath + ": PackageReference " + identity + " requires an exact entry in msbuild_sync.package_lock; declare the closed package set and rerun sync");
            }
        }
    }

    private static void ValidateTraversalAndInference(
        Project project,
        string relativePath,
        bool traversal,
        ProjectRootElement[] documents,
        ProjectBinding binding,
        bool inferReferences)
    {
        if (traversal && project.GetPropertyValue("TraversalSkipUnsupportedProjects").Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Traversal execution-time project skipping is not supported; use conditional ProjectReference items: " + relativePath);
        }
        if (traversal && (project.GetPropertyValue("TraversalPublishGlobalProperties").Length != 0 ||
            project.GetItems("ProjectReference").Any(reference => reference.GetMetadataValue("Targets").Length != 0 ||
                new[] { "Build", "Pack", "Publish" }.Any(target => reference.GetMetadataValue(target).Equals("false", StringComparison.OrdinalIgnoreCase)))))
        {
            throw new InvalidDataException("Traversal per-reference target selection requires conditional ProjectReference items and explicit graph properties: " + relativePath);
        }
        if (inferReferences && (documents.Length != 1 || binding.ReferenceBoundary != true ||
            project.Xml.Targets.Count != 0 || project.Xml.UsingTasks.Count != 0 ||
            project.Xml.RawXml.Contains("$([", StringComparison.Ordinal) ||
            project.Xml.Items.Any(item => item.ItemType is not ("ProjectReference" or "PackageReference" or "EmbeddedResource" or "Compile") ||
                item.Metadata.Any(metadata => item.ItemType != "PackageReference" || metadata.Name != "Version")) ||
            project.Xml.Properties.Any(property => property.Name is not ("OutputType" or "TargetFramework" or "UseAppHost" or "Nullable" or "ImplicitUsings"))))
        {
            throw new InvalidDataException("Reference inference requires reviewed SDK projects without custom build logic: " + relativePath);
        }
    }

    private static (HashSet<string> Declared, List<string> Generated) CollectProjectInputs(
        Project project,
        string relativePath,
        bool cpp,
        ProjectRootElement[] documents,
        ProjectBinding binding,
        GraphMappings mappings,
        string root,
        string sdkRoot,
        WorkspaceView? view,
        bool inferReferences,
        Func<string, string> relative,
        Func<string, bool> isSdk,
        Func<string, bool> isRestored,
        Func<string, bool> isBoundReference,
        ConcurrentDictionary<string, byte> definitions,
        ConcurrentDictionary<string, byte> evaluationProducers,
        ConcurrentDictionary<string, byte> customRestoreDocuments,
        ConcurrentDictionary<string, byte> compilerSources)
    {
        var taskInputs = documents.SelectMany(document => mappings.Inputs(document, relative(document.FullPath), binding)).ToArray();
        string[] fileItems = cpp ? [.. MSBuildPolicy.TrackedFileItemKinds, .. MSBuildPolicy.NativeFileItemKinds] : MSBuildPolicy.TrackedFileItemKinds;
        var unsupportedItems = project.AllEvaluatedItems
            .Where(item => !isSdk(item.Xml.ContainingProject.FullPath) && !isRestored(item.Xml.ContainingProject.FullPath))
            .Select(item => item.ItemType).Distinct(StringComparer.Ordinal)
            .Where(type => !fileItems.Contains(type, cpp ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal) && !binding.InputItems.ContainsKey(type) &&
                !binding.EvaluationItems.Contains(type, StringComparer.Ordinal) && type is not "PackageReference" and not "PackageVersion" and not "GlobalPackageReference" and not "ProjectReference" and not "InternalsVisibleTo" and not "Using" and not "FrameworkReference" and not "Reference" and not "AssemblyAttribute")
            .Order(StringComparer.Ordinal).ToArray();
        if (unsupportedItems.Length != 0)
        {
            throw new InvalidDataException("Graph sync item requires contract transfer in " + relativePath + ": " + string.Join(", ", unsupportedItems));
        }
        foreach (var document in documents.Where(document => document.Targets.Count != 0 || document.UsingTasks.Count != 0 ||
            document.Imports.Count != 0 || document.Children.OfType<ProjectSdkElement>().Any()))
        {
            customRestoreDocuments.TryAdd(relative(document.FullPath), 0);
        }
        var declared = new HashSet<string>(documents.Select(document => relative(document.FullPath)), StringComparer.Ordinal);
        foreach (var document in declared)
        {
            definitions.TryAdd(document, 0);
        }
        // Reviewed evaluation items can contain file globs outside the
        // selected graph. Preserve those members in Build and Restore:
        // evaluating a smaller source view would change their values.
        foreach (var item in binding.EvaluationItems.SelectMany(project.GetItems))
        {
            var member = item.GetMetadataValue("FullPath");
            if (member.Length != 0 && File.Exists(member) && !isSdk(member) && !isRestored(member))
            {
                var memberPath = relative(member);
                declared.Add(memberPath);
                // Bazel tracks producer bytes. Restore needs their
                // membership and, unless build-only, their contents.
                // Actual imports remain definitions above.
                if (view?.Labels.ContainsKey(memberPath) == true)
                {
                    evaluationProducers.TryAdd(memberPath, 0);
                }
                else
                {
                    definitions.TryAdd(memberPath, 0);
                }
            }
        }
        foreach (var input in taskInputs)
        {
            if (!File.Exists(Path.Combine(root, input)))
            {
                throw new InvalidDataException("Missing declared graph task input: " + input);
            }
            declared.Add(input);
        }
        var signingKey = project.GetPropertyValue("AssemblyOriginatorKeyFile");
        if (signingKey.Length != 0)
        {
            var keyPath = Path.GetFullPath(signingKey.Replace('\\', '/'), Path.GetDirectoryName(project.FullPath)!);
            if (!File.Exists(keyPath))
            {
                throw new InvalidDataException("Missing signing key input: " + keyPath);
            }
            if (!isSdk(keyPath) && !isRestored(keyPath))
            {
                declared.Add(relative(keyPath));
            }
        }
        declared.UnionWith(project.GetItems("Reference").Select(reference => reference.GetMetadataValue("HintPath") is { Length: > 0 } hint ? hint : reference.EvaluatedInclude)
            .Select(value => Path.GetFullPath(value.Replace('\\', '/'), Path.GetDirectoryName(project.FullPath)!))
            .Where(isBoundReference).Select(relative));

        var generated = new List<string>();
        foreach (var item in fileItems.Concat(binding.InputItems.Keys).SelectMany(project.GetItems))
        {
            if (AnalyzerConfigs.IsAmbient(item, root, sdkRoot))
            {
                continue;
            }
            var fullPath = item.GetMetadataValue("FullPath");
            if (fullPath.Length == 0 || isSdk(fullPath) || isRestored(fullPath) ||
                (item.ItemType == "None" && isSdk(item.Xml.ContainingProject.FullPath) && view?.IsEvaluationOnly(relative(fullPath)) == true))
            {
                continue;
            }
            if (!File.Exists(fullPath) && (isSdk(item.Xml.ContainingProject.FullPath) ||
                (item.ItemType == "GlobalAnalyzerConfigFiles" && isRestored(item.Xml.ContainingProject.FullPath))))
            {
                continue;
            }
            if (RelativePathComponents.LogicalRelative(root, fullPath).StartsWith("../", StringComparison.Ordinal))
            {
                throw new InvalidDataException("Graph item outside workspace: " + item.ItemType + " " + fullPath + " from " + item.Xml.ContainingProject.FullPath);
            }
            // Outer dispatchers can evaluate language-dependent Compile
            // placeholders. Keep existing files: outer evaluation may still
            // expose them to validation and reviewed custom targets.
            if (!File.Exists(fullPath) && item.ItemType == "Compile" &&
                project.GetPropertyValue("IsCrossTargetingBuild") == "true" && !project.Targets.ContainsKey("CoreCompile"))
            {
                continue;
            }
            // Reviewed targets can describe inner generated artifacts in
            // outer evaluation. The dispatcher's intermediate placeholder
            // has no producer; configured inner nodes own the real paths.
            var intermediate = project.GetPropertyValue("IntermediateOutputPath");
            if (!File.Exists(fullPath) && intermediate.Length != 0 &&
                project.GetPropertyValue("IsCrossTargetingBuild") == "true" && !project.Targets.ContainsKey("CoreCompile") &&
                fullPath.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(intermediate.Replace('\\', '/'),
                    Path.GetDirectoryName(project.FullPath)!)) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                continue;
            }
            var itemPath = relative(fullPath);
            if (item.ItemType == "Compile")
            {
                compilerSources.TryAdd(itemPath, 0);
            }
            else if (inferReferences && itemPath.EndsWith(".cs", StringComparison.Ordinal))
            {
                throw new InvalidDataException("Reference inference requires Compile-only C# inputs: " + itemPath);
            }
            if (itemPath is GraphStarlarkEmitter.ContractName or GraphStarlarkEmitter.BuildName)
            {
                continue;
            }
            generated.Add(itemPath);
        }
        return (declared, generated);
    }
}
