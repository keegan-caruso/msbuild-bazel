using System.Collections.Concurrent;
using System.Text.Json;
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
    ConcurrentDictionary<string, string[]> inputs,
    ConcurrentDictionary<string, string[]> fixedInputs,
    ConcurrentDictionary<string, string[]> outputs,
    ConcurrentDictionary<string, string> directoryBuildPaths,
    ConcurrentDictionary<string, byte> definitions,
    ConcurrentDictionary<string, byte> evaluationProducers,
    ConcurrentDictionary<string, byte> customRestoreDocuments,
    ConcurrentDictionary<string, byte> compilerSources,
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
    internal bool StandardSdkRestore => standardSdkRestore;
    internal bool PlainReferences => plainReferences;

    internal string Relative(string path)
    {
        if (RelativePathComponents.IsDirectoryBuildProbe(path))
        {
            path = directoryBuildPaths.GetOrAdd(path, RelativePathComponents.AuthoredDirectoryBuildPath);
        }
        var relative = WorkspaceView.Safe(Path.GetRelativePath(root, path).Replace('\\', '/'));
        var parent = Path.GetDirectoryName(Path.GetFullPath(path));
        while (parent is not null && parent != root)
        {
            if (File.Exists(Path.Combine(parent, "BUILD")) || File.Exists(Path.Combine(parent, "BUILD.bazel")))
            {
                throw new InvalidDataException("Graph sync requires a root Bazel package: " + relative);
            }
            parent = Path.GetDirectoryName(parent);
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
    internal static readonly string[] FileItems =
    [
        "Compile", "EmbeddedResource", "Content", "None", "AdditionalFiles",
        "Analyzer", "EditorConfigFiles", "GlobalAnalyzerConfigFiles", "RazorGenerate"
    ];

    internal static EvaluatedGraph Evaluate(
        ProjectCollection collection,
        string root,
        string sdk,
        string sdkRoot,
        string[] entries,
        bool solution,
        Dictionary<string, string> properties,
        WorkspaceView? view,
        bool packageBuild,
        GraphMappings mappings,
        GraphEvaluationWorkspace? restored,
        bool resolveReferences,
        IReadOnlySet<string>? declaredSources,
        bool inferReferences)
    {
        var inputs = new ConcurrentDictionary<string, string[]>();
        var fixedInputs = new ConcurrentDictionary<string, string[]>();
        var deferred = new ConcurrentDictionary<string, List<string>>();
        var outputs = new ConcurrentDictionary<string, string[]>();
        var directoryBuildPaths = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var definitions = new ConcurrentDictionary<string, byte>();
        var evaluationProducers = new ConcurrentDictionary<string, byte>();
        var customRestoreDocuments = new ConcurrentDictionary<string, byte>();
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
            ["NETCoreSdkBundledVersionsProps"] = Path.Combine(sdk, "Microsoft.NETCoreSdk.BundledVersions.props"),
            ["PathMap"] = root + "=/_/workspace," + sdkRoot + "=/_/sdk"
        };
        foreach (var (name, path) in view?.GraphToolProperties ?? [])
        {
            GraphGenerator.ValidateToolProperty(name, evaluationProperties);
            evaluationProperties.Add(name, GraphEntryProperties.ToolValue(name, Path.Combine(root, path)));
        }

        bool IsSdk(string path) =>
            Path.GetFullPath(path).StartsWith(sdkRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal);

        bool IsRestored(string path)
        {
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            return packageBuild && (relative.StartsWith(".nuget/", StringComparison.Ordinal) ||
                relative.EndsWith(".nuget.g.props", StringComparison.Ordinal) ||
                relative.EndsWith(".nuget.g.targets", StringComparison.Ordinal) ||
                restored?.HelperAssetsDirectories.Any(pair => CppCliOutputPaths.Outputs(mappings.CppCliHelpers[pair.Key].Project, pair.Value)
                    .Concat(restored.HelperReferenceCaches[pair.Key]).Contains(relative, StringComparer.Ordinal)) == true);
        }

        string Relative(string path)
        {
            if (RelativePathComponents.IsDirectoryBuildProbe(path))
            {
                path = directoryBuildPaths.GetOrAdd(path, RelativePathComponents.AuthoredDirectoryBuildPath);
            }
            var relative = WorkspaceView.Safe(Path.GetRelativePath(root, path).Replace('\\', '/'));
            var parent = Path.GetDirectoryName(Path.GetFullPath(path));
            while (parent is not null && parent != root)
            {
                if (File.Exists(Path.Combine(parent, "BUILD")) || File.Exists(Path.Combine(parent, "BUILD.bazel")))
                {
                    throw new InvalidDataException("Graph sync requires a root Bazel package: " + relative);
                }
                parent = Path.GetDirectoryName(parent);
            }
            return relative;
        }

        bool IsBoundReference(string path) =>
            path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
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
                // ProjectGraph may load several definitions concurrently. An authored
                // Restore choice or a different SDK disables inference for the graph.
                if (project.Xml.Sdk != "Microsoft.NET.Sdk" ||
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
                var (traversal, cpp) = ValidateSupportedProject(project, path, mappings, Relative, IsSdk, IsRestored, IsBoundReference);
                ValidatePackageReferences(project, path, packageBuild, packageIdentities, Relative);
                var documents = project.Imports.Select(import => import.ImportedProject).Append(project.Xml)
                    .Where(document => !IsSdk(document.FullPath) && !IsRestored(document.FullPath))
                    .DistinctBy(document => document.FullPath).ToArray();
                var binding = mappings.ForProject(Relative(path), project.GetPropertyValue("TargetFramework"));
                ValidateTraversalAndInference(project, path, traversal, documents, binding, inferReferences, Relative);
                var (declared, generated) = CollectProjectInputs(
                    project, path, cpp, documents, binding, root, sdkRoot, view, inferReferences,
                    Relative, IsSdk, IsRestored, IsBoundReference,
                    definitions, evaluationProducers, customRestoreDocuments, compilerSources);

                var instance = project.CreateProjectInstance();
                if (cpp && mappings.CppCliHelpers.TryGetValue(Relative(path), out var helper))
                {
                    helper.ValidateNode(root, instance);
                }
                AnalyzerConfigs.Bound(project, instance, root, sdkRoot);
                outputs[ConfiguredProjectKey.Create(instance)] = GraphProjectKind.IsTraversal(instance) ? [] : binding.OutputFiles
                    .SelectMany(value => project.ExpandString(value).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    .Select(value => Relative(Path.GetFullPath(value.Replace('\\', '/'), root)))
                    .Distinct().Order(StringComparer.Ordinal).ToArray();
                deferred[ConfiguredProjectKey.Create(instance)] = generated;
                inputs[ConfiguredProjectKey.Create(instance)] = declared.Order(StringComparer.Ordinal).ToArray();
                fixedInputs[ConfiguredProjectKey.Create(instance)] = inputs[ConfiguredProjectKey.Create(instance)];
                return instance;
            }));

        var evaluated = new EvaluatedGraph(
            root, sdk, sdkRoot, entries, solution, properties, evaluationProperties, packageBuild, lockedStaticRestore,
            packageIdentities, restored, graph, inputs, fixedInputs, outputs, directoryBuildPaths,
            definitions, evaluationProducers, customRestoreDocuments, compilerSources, standardSdkRestore, plainReferences);

        foreach (var node in graph.ProjectNodes)
        {
            var files = inputs[ConfiguredProjectKey.Create(node.ProjectInstance)].ToHashSet(StringComparer.Ordinal);
            var produced = evaluated.Dependencies(node).Append(node).SelectMany(dependency =>
                outputs[ConfiguredProjectKey.Create(dependency.ProjectInstance)].Select(path => Path.Combine(root, path))
                    .Append(dependency.ProjectInstance.GetPropertyValue("TargetPath"))).ToHashSet(StringComparer.Ordinal);
            foreach (var path in deferred[ConfiguredProjectKey.Create(node.ProjectInstance)])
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
            inputs[ConfiguredProjectKey.Create(node.ProjectInstance)] = files.Order(StringComparer.Ordinal).ToArray();
        }
        return evaluated;
    }

    private static bool ImplicitPackageIsLocked(Project project, string id, HashSet<string> identities)
    {
        var assets = project.GetPropertyValue("ProjectAssetsFile");
        if (!File.Exists(assets))
        {
            return false;
        }
        using var json = JsonDocument.Parse(File.ReadAllText(assets));
        return json.RootElement.GetProperty("libraries").EnumerateObject().Any(library =>
            library.Name.StartsWith(id + "/", StringComparison.OrdinalIgnoreCase) && identities.Contains(library.Name) &&
            library.Value.GetProperty("type").GetString() == "package");
    }

    private static (bool Traversal, bool Cpp) ValidateSupportedProject(
        Project project,
        string path,
        GraphMappings mappings,
        Func<string, string> relative,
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
        var cpp = Path.GetExtension(path) == ".vcxproj";
        var cli = cpp && project.GetPropertyValue("CLRSupport") == "NetCore" && project.GetPropertyValue("ConfigurationType") == "DynamicLibrary";
        if (cpp && ((!cli && !mappings.CppCliHelpers.ContainsKey(relative(path))) ||
            project.GetPropertyValue("TargetPath").Length == 0 || !project.Targets.ContainsKey("Build")))
        {
            throw new InvalidDataException("Expected a C++/CLI NetCore dynamic library or a mapped native library with Build and TargetPath: " + relative(path));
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
            throw new InvalidDataException("Graph sync requires a supported .NET SDK project with SDK/package-owned or label-bound assembly references: " + relative(path) + "; " +
                string.Join("; ", project.GetItems("Reference").Select(item => item.EvaluatedInclude + "=" + item.GetMetadataValue("HintPath"))));
        }
        if (project.GetPropertyValue("ArcadeSdkBuildTasksAssembly").Length != 0 &&
            new[] { "OfficialBuild", "DotNetUseShippingVersions" }.Any(name => project.GetPropertyValue(name).Equals("true", StringComparison.OrdinalIgnoreCase)) &&
            project.GetPropertyValue("OfficialBuildId").Length == 0)
        {
            throw new InvalidDataException("Arcade date-based versioning requires an explicit OfficialBuildId: " + relative(path));
        }
        return (traversal, cpp);
    }

    private static void ValidatePackageReferences(
        Project project,
        string path,
        bool packageBuild,
        HashSet<string> packageIdentities,
        Func<string, string> relative)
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
                ImplicitPackageIsLocked(project, package.EvaluatedInclude, packageIdentities)))
            {
                throw new InvalidDataException(relative(path) + ": PackageReference " + identity + " requires an exact entry in msbuild_sync.package_lock; declare the closed package set and rerun sync");
            }
        }
    }

    private static void ValidateTraversalAndInference(
        Project project,
        string path,
        bool traversal,
        ProjectRootElement[] documents,
        ProjectBinding binding,
        bool inferReferences,
        Func<string, string> relative)
    {
        if (traversal && project.GetPropertyValue("TraversalSkipUnsupportedProjects").Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Traversal execution-time project skipping is not supported; use conditional ProjectReference items: " + relative(path));
        }
        if (traversal && (project.GetPropertyValue("TraversalPublishGlobalProperties").Length != 0 ||
            project.GetItems("ProjectReference").Any(reference => reference.GetMetadataValue("Targets").Length != 0 ||
                new[] { "Build", "Pack", "Publish" }.Any(target => reference.GetMetadataValue(target).Equals("false", StringComparison.OrdinalIgnoreCase)))))
        {
            throw new InvalidDataException("Traversal per-reference target selection requires conditional ProjectReference items and explicit graph properties: " + relative(path));
        }
        if (inferReferences && (documents.Length != 1 || binding.ReferenceBoundary != true ||
            project.Xml.Targets.Count != 0 || project.Xml.UsingTasks.Count != 0 ||
            project.Xml.RawXml.Contains("$([", StringComparison.Ordinal) ||
            project.Xml.Items.Any(item => item.ItemType is not ("ProjectReference" or "PackageReference" or "EmbeddedResource" or "Compile") ||
                item.Metadata.Any(metadata => item.ItemType != "PackageReference" || metadata.Name != "Version")) ||
            project.Xml.Properties.Any(property => property.Name is not ("OutputType" or "TargetFramework" or "UseAppHost" or "Nullable" or "ImplicitUsings"))))
        {
            throw new InvalidDataException("Reference inference requires reviewed SDK projects without custom build logic: " + relative(path));
        }
    }

    private static (HashSet<string> Declared, List<string> Generated) CollectProjectInputs(
        Project project,
        string path,
        bool cpp,
        ProjectRootElement[] documents,
        ProjectBinding binding,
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
        var taskInputs = documents.SelectMany(document => GraphMappings.Inputs(document, relative(document.FullPath), binding)).ToArray();
        string[] fileItems = cpp ? [.. FileItems, "ClCompile", "ClInclude"] : FileItems;
        var unsupportedItems = project.AllEvaluatedItems
            .Where(item => !isSdk(item.Xml.ContainingProject.FullPath) && !isRestored(item.Xml.ContainingProject.FullPath))
            .Select(item => item.ItemType).Distinct(StringComparer.Ordinal)
            .Where(type => !fileItems.Contains(type, cpp ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal) && !binding.InputItems.ContainsKey(type) &&
                !binding.EvaluationItems.Contains(type, StringComparer.Ordinal) && type is not "PackageReference" and not "PackageVersion" and not "GlobalPackageReference" and not "ProjectReference" and not "InternalsVisibleTo" and not "Using" and not "FrameworkReference" and not "Reference" and not "AssemblyAttribute")
            .Order(StringComparer.Ordinal).ToArray();
        if (unsupportedItems.Length != 0)
        {
            throw new InvalidDataException("Graph sync item requires contract transfer in " + relative(path) + ": " + string.Join(", ", unsupportedItems));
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
