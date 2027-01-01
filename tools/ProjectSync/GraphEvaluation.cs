using System.Collections.Concurrent;
using System.Xml.Linq;
using Microsoft.Build.Construction;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Execution;
using Microsoft.Build.Graph;

namespace RulesMSBuild.ProjectSync;

internal static class GraphEvaluation
{
    private sealed class EvaluationState(bool lockedStaticRestore, HashSet<string> packageIdentities)
    {
        private bool standardSdkRestore = true;
        private bool plainReferences = true;
        private bool groupRestore = true;

        internal bool LockedStaticRestore { get; } = lockedStaticRestore;
        internal HashSet<string> PackageIdentities { get; } = packageIdentities;
        internal ConcurrentDictionary<string, List<string>> Deferred { get; } = new();
        internal bool StandardSdkRestore => Volatile.Read(ref standardSdkRestore);
        internal bool PlainReferences => Volatile.Read(ref plainReferences);
        internal bool GroupRestore => Volatile.Read(ref groupRestore);

        internal void DisableStandardSdkRestore() => Volatile.Write(ref standardSdkRestore, false);
        internal void DisablePlainReferences() => Volatile.Write(ref plainReferences, false);
        internal void DisableGroupRestore() => Volatile.Write(ref groupRestore, false);
    }

    internal static EvaluatedGraph Evaluate(
        ProjectCollection collection,
        SyncOptions options,
        string sdkRoot,
        bool solution,
        Dictionary<string, string> properties,
        GraphEvaluationWorkspace? restored)
    {
        var root = options.Root;
        var entries = options.Entries;
        var view = options.View;
        var packageBuild = options.PackageBuild;
        var mappings = options.ResolvedMappings;
        var inventory = new EvaluationInventory(options.ContractOnly && options.DeclaredSources is not null);
        // Only an explicit global choice on a single reviewed entry can
        // change the NuGet walk used by both qualification and cached Restore.
        var lockedStaticRestore = packageBuild && options.ResolveReferences && entries.Length == 1 &&
            options.DeclaredSources is not null && view?.DefaultPackageLock is not null &&
            mappings.Properties.TryGetValue("RestoreUseStaticGraphEvaluation", out var mode) && mode == "true";
        if (solution)
        {
            inventory.Definitions.TryAdd(entries[0], 0);
        }
        var packageIdentities = view?.GraphPackageIdentities(packageBuild) ?? [];
        var evaluationProperties = CreateEvaluationProperties(options, sdkRoot, properties);
        var context = CreateInputContext(options, sdkRoot, restored, inventory);
        var state = new EvaluationState(lockedStaticRestore, packageIdentities);
        var evaluationContext = EvaluationContext.Create(EvaluationContext.SharingPolicy.Shared);
        var graph = new ProjectGraph(
            entries.Select(path => new ProjectGraphEntryPoint(
                Path.Combine(root, WorkspaceView.Safe(path)),
                GraphEntryProperties.For(path, evaluationProperties, mappings.EntryProperties))),
            collection,
            (path, globals, projects) => EvaluateProjectNode(path, globals, projects, evaluationContext, context, state));

        var evaluated = new EvaluatedGraph(
            new(options, sdkRoot, solution, properties, evaluationProperties, restored),
            inventory, new(lockedStaticRestore, packageIdentities, state.StandardSdkRestore, state.PlainReferences,
                state.GroupRestore && mappings.Properties.Keys.All(IsGroupRestoreProperty)), graph);
        ResolveDeferredInputs(evaluated, inventory, state.Deferred);
        return evaluated;
    }

    private static Dictionary<string, string> CreateEvaluationProperties(
        SyncOptions options,
        string sdkRoot,
        Dictionary<string, string> properties)
    {
        var evaluationProperties = new Dictionary<string, string>(properties)
        {
            ["ImportProjectExtensionProps"] = options.PackageBuild ? "true" : "false",
            ["ImportProjectExtensionTargets"] = options.PackageBuild ? "true" : "false",
            ["UseSharedCompilation"] = "false",
            ["Deterministic"] = "true",
            // Import selected SDK facts before it initializes NetCoreSdkRoot itself.
            ["NETCoreSdkBundledVersionsProps"] = MSBuildPolicy.BundledVersionsProps(options.Sdk),
            ["PathMap"] = options.Root + "=/_/workspace," + sdkRoot + "=/_/sdk"
        };
        foreach (var (name, path) in options.View?.GraphToolProperties ?? [])
        {
            GraphGenerator.ValidateToolProperty(name, evaluationProperties);
            evaluationProperties.Add(name, GraphEntryProperties.ToolValue(name, Path.Combine(options.Root, path)));
        }
        return evaluationProperties;
    }

    private static InputContext CreateInputContext(
        SyncOptions options,
        string sdkRoot,
        GraphEvaluationWorkspace? restored,
        EvaluationInventory inventory)
    {
        var root = options.Root;
        var view = options.View;
        var packageBuild = options.PackageBuild;
        var mappings = options.ResolvedMappings;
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
            EvaluatedGraph.ToRelative(root, path, inventory.DirectoryBuildPaths, inventory.VerifiedDirectories);

        bool IsBoundReference(string path) =>
            path.StartsWith(rootPrefix, StringComparison.Ordinal) &&
            view?.Labels.ContainsKey(Relative(path)) == true;

        return new InputContext(options, sdkRoot, Relative, IsSdk, IsRestored, IsBoundReference, inventory);
    }

    private static Microsoft.Build.Execution.ProjectInstance EvaluateProjectNode(
        string path,
        Dictionary<string, string> globals,
        ProjectCollection projects,
        EvaluationContext evaluationContext,
        InputContext context,
        EvaluationState state)
    {
        var (options, sdkRoot, relative, isSdk, isRestored, isBoundReference, inventory) = context;
        var root = options.Root;
        var mappings = options.ResolvedMappings;
        var project = Project.FromFile(path, new ProjectOptions
        {
            GlobalProperties = globals,
            ProjectCollection = projects,
            // Graph builds do not need IDE-only items from inactive conditions.
            LoadSettings = ProjectLoadSettings.DoNotEvaluateElementsWithFalseCondition,
            EvaluationContext = evaluationContext
        });
        var isStandardNetSdk = project.Xml.Sdk == "Microsoft.NET.Sdk";
        inventory.StandardNetSdkProjects[project.FullPath] = isStandardNetSdk;
        var relativePath = relative(path);
        var (traversal, cpp) = ValidateSupportedProject(project, path, relativePath, mappings, isSdk, isRestored, isBoundReference);
        // ProjectGraph may load several definitions concurrently. An authored
        // Restore choice or unsupported SDK disables inference for the graph.
        if (!isStandardNetSdk && !(options.PackageBuild && traversal) ||
            project.GetProperty("RestoreUseStaticGraphEvaluation") is { } setting &&
                !(setting.IsGlobalProperty && (setting.EvaluatedValue.Equals("false", StringComparison.OrdinalIgnoreCase) ||
                    state.LockedStaticRestore && setting.EvaluatedValue == "true")) ||
            project.Xml.Properties.Any(property => property.Name.StartsWith("Restore", StringComparison.OrdinalIgnoreCase)) ||
            !options.PackageBuild && project.GetItems("PackageReference").Count != 0)
        {
            state.DisableStandardSdkRestore();
        }
        if (project.Xml.Items.Any(item => item.ItemType.Equals("ProjectReference", StringComparison.OrdinalIgnoreCase) && item.Metadata.Count != 0))
        {
            state.DisablePlainReferences();
        }
        if (options.CompileMembership && project.GetPropertyValue("PublishAot").Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("NativeAOT requires a full SDK and offline Restore. Set full_sync = True on msbuild_contract and managed_sdk = False on msbuild_graph: " + relativePath);
        }
        ValidatePackageReferences(project, relativePath, options.PackageBuild, state.PackageIdentities, inventory.AssetsCache);
        var documents = project.Imports.Select(import => import.ImportedProject).Append(project.Xml)
            .Where(document => !isSdk(document.FullPath) && !isRestored(document.FullPath))
            .DistinctBy(document => document.FullPath).ToArray();
        if (options.GroupPlan is not null && documents.Any(document => !IsGroupRestoreDocument(document)))
        {
            state.DisableGroupRestore();
        }
        var binding = mappings.ForProject(relativePath, project.GetPropertyValue("TargetFramework"));
        ValidateTraversal(project, relativePath, traversal);
        var classifyReferences = options.TryInferGroupReferences || options.ClassifyReferences;
        var reviewedSdkDocuments = (options.InferReferences || classifyReferences) &&
            binding.ReferenceBoundary == true && documents.All(document => IsInferenceDocument(document, document == project.Xml));
        if (options.InferReferences && !reviewedSdkDocuments)
        {
            throw new InvalidDataException("Reference inference requires reviewed SDK projects without custom build logic: " + relativePath);
        }
        if (options.CompileMembership && (documents.Length != 1 || !SupportsCompileMembership(project, relativePath)))
        {
            throw new InvalidDataException("Compile membership requires plain C# SDK projects with literal properties and items and no authored imports or targets. Set full_sync = True on msbuild_contract: " + relativePath);
        }
        var (declared, generated) = CollectProjectInputs(project, relativePath, cpp, documents, binding, context);

        var instance = project.CreateProjectInstance();
        if (cpp && mappings.CppCliHelpers.TryGetValue(relativePath, out var helper))
        {
            helper.ValidateNode(root, instance);
        }
        AnalyzerConfigs.Bound(project, instance, root, sdkRoot);
        var key = ConfiguredProjectKey.Create(instance);
        if (classifyReferences && reviewedSdkDocuments)
        {
            inventory.ReviewedReferenceDocuments.TryAdd(key, 0);
        }
        inventory.Outputs[key] = GraphProjectKind.IsTraversal(instance) ? [] : binding.OutputFiles
            .SelectMany(value => project.ExpandString(value).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(value => relative(Path.GetFullPath(value.Replace('\\', '/'), root)))
            .Distinct().Order(StringComparer.Ordinal).ToArray();
        state.Deferred[key] = generated;
        var sortedDeclared = declared.Order(StringComparer.Ordinal).ToArray();
        inventory.Inputs[key] = sortedDeclared;
        inventory.FixedInputs[key] = sortedDeclared;
        return instance;
    }

    private static void ResolveDeferredInputs(
        EvaluatedGraph evaluated,
        EvaluationInventory inventory,
        ConcurrentDictionary<string, List<string>> deferred)
    {
        var root = evaluated.Root;
        foreach (var node in evaluated.Graph.ProjectNodes)
        {
            var key = evaluated.Key(node);
            var files = inventory.Inputs[key].ToHashSet(StringComparer.Ordinal);
            var produced = new HashSet<string>(RelativePathComponents.NativeComparer);
            foreach (var dependency in evaluated.Dependencies(node).Append(node))
            {
                produced.UnionWith(inventory.Outputs[evaluated.Key(dependency)]);
                var targetPath = dependency.ProjectInstance.GetPropertyValue("TargetPath");
                if (Path.IsPathRooted(targetPath))
                {
                    var relativeTarget = RelativePathComponents.LogicalRelative(root, targetPath);
                    if (!Path.IsPathRooted(relativeTarget) && !relativeTarget.StartsWith("../", StringComparison.Ordinal) && relativeTarget != "..")
                    {
                        produced.Add(relativeTarget);
                    }
                }
            }
            foreach (var path in deferred[key])
            {
                // ProjectReference outputs are scheduled by MSBuild. They are
                // dependency results, never source files copied from a prior build.
                if (produced.Contains(path))
                {
                    continue;
                }
                if (!File.Exists(Path.Combine(root, path)))
                {
                    throw new InvalidDataException("Graph sync input does not exist and has no project producer: " + path);
                }
                files.Add(path);
            }
            inventory.Inputs[key] = files.Order(StringComparer.Ordinal).ToArray();
        }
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
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var il = extension == ".ilproj" && sdkNames.Contains("Microsoft.NET.Sdk.IL", StringComparer.Ordinal) &&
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
        if (!supportedSdks || (extension == ".ilproj" && !il) || (extension == ".proj" && !traversal && !noTargets) ||
            (!traversal && !noTargets && !managed && !cpp) ||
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

    internal static string PackageVersion(Project project, ProjectItem package) =>
        PackageVersion(package.GetMetadataValue, project.GetPropertyValue, () => project.GetItems("PackageVersion")
            .SingleOrDefault(item => item.EvaluatedInclude.Equals(package.EvaluatedInclude, StringComparison.OrdinalIgnoreCase))?.GetMetadataValue("Version"));

    internal static string PackageVersion(ProjectInstance project, ProjectItemInstance package) =>
        PackageVersion(package.GetMetadataValue, project.GetPropertyValue, () => project.GetItems("PackageVersion")
            .SingleOrDefault(item => item.EvaluatedInclude.Equals(package.EvaluatedInclude, StringComparison.OrdinalIgnoreCase))?.GetMetadataValue("Version"));

    private static string PackageVersion(Func<string, string> metadata, Func<string, string> property, Func<string?> central)
    {
        var version = metadata("VersionOverride");
        if (version.Length == 0)
        {
            version = metadata("Version");
        }
        if (version.Length == 0 && property("ManagePackageVersionsCentrally").Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            version = central() ?? "";
        }
        return version;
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
            var version = PackageVersion(project, package);
            var identity = package.EvaluatedInclude + "/" + version;
            if (!packageIdentities.Contains(identity) && !(packageBuild && package.GetMetadataValue("IsImplicitlyDefined").Equals("true", StringComparison.OrdinalIgnoreCase) &&
                ImplicitPackageIsLocked(project, package.EvaluatedInclude, packageIdentities, assetsCache)))
            {
                throw new InvalidDataException(relativePath + ": PackageReference " + identity + " requires an exact entry in msbuild_sync.package_lock; declare the closed package set and rerun sync");
            }
        }
    }

    private static void ValidateTraversal(Project project, string relativePath, bool traversal)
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
    }

    private static bool IsInferenceDocument(ProjectRootElement document, bool isProject)
    {
        if ((!isProject && (Path.GetFileName(document.FullPath) != "Directory.Build.props" || !string.IsNullOrEmpty(document.Sdk) ||
                document.PropertyGroups.Any(group => group.Condition.Length != 0) ||
                document.Properties.Any(property => property.Condition.Length != 0 || property.Value.IndexOfAny(['$', '@', '%']) >= 0))) ||
            !string.IsNullOrEmpty(document.InitialTargets) || !string.IsNullOrEmpty(document.TreatAsLocalProperty) ||
            document.RawXml.Contains("$([", StringComparison.Ordinal) ||
            document.Children.Any(child => child is not ProjectPropertyGroupElement && !(isProject && child is ProjectItemGroupElement)))
        {
            return false;
        }
        return document.Properties.All(property => property.Name is "OutputType" or "TargetFramework" or "UseAppHost" or "Nullable" or "ImplicitUsings" or
            "DisableTransitiveProjectReferences" or "LangVersion" or "NoWarn" or "TreatWarningsAsErrors") &&
            document.Items.All(item => (item.ItemType is "ProjectReference" or "PackageReference" or "EmbeddedResource" or "Compile") &&
                item.Metadata.All(metadata => item.ItemType == "PackageReference" && metadata.Name == "Version"));
    }

    // Portable Restore exports the SDK asset files. A project or import that
    // hooks Restore or adds additional outputs needs a fresh execution root.
    private static bool IsGroupRestoreDocument(ProjectRootElement document) =>
        string.IsNullOrEmpty(document.InitialTargets) && string.IsNullOrEmpty(document.TreatAsLocalProperty) &&
        document.Children.All(child => child is ProjectPropertyGroupElement or ProjectItemGroupElement or ProjectImportElement) &&
        document.Imports.All(import => string.IsNullOrEmpty(import.Sdk)) &&
        document.Properties.All(property => IsGroupRestoreProperty(property.Name)) &&
        document.Items.All(item => item.ItemType is "Compile" or "ProjectReference" or "EmbeddedResource" or "None" or
            "Content" or "PackageReference" or "PackageVersion" or "Using");

    private static bool IsGroupRestoreProperty(string name) => name is "TargetFramework" or "OutputType" or "UseAppHost" or
        "Nullable" or "ImplicitUsings" or "LangVersion" or "EnableDefaultCompileItems" or "NoWarn" or "TreatWarningsAsErrors" or
        "DefineConstants" or "DisableTransitiveProjectReferences" or "EnableSourceControlManagerQueries" or
        "ManagePackageVersionsCentrally" or "CentralPackageTransitivePinningEnabled" or "CentralPackageVersionOverrideEnabled";

    private sealed record InputContext(SyncOptions Options, string SdkRoot, Func<string, string> Relative,
        Func<string, bool> IsSdk, Func<string, bool> IsRestored, Func<string, bool> IsBoundReference, EvaluationInventory Inventory);

    internal static bool SupportsCompileMembership(Project project, string relativePath)
    {
        if (project.Xml.Sdk is not ("Microsoft.NET.Sdk" or "Microsoft.NET.Sdk.Web") ||
            !relativePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Validate the authored XML, including inactive elements and decoded
        // values. The allowed declarations cannot evaluate property functions
        // or register tasks that could observe the projected source contents.
        var xml = XElement.Parse(project.Xml.RawXml);
        return xml.Attributes().All(attribute => attribute.IsNamespaceDeclaration || attribute.Name == "Sdk") &&
            xml.Elements().All(group => !group.HasAttributes && (group.Name.LocalName switch
            {
                "PropertyGroup" => group.Elements().All(property =>
                    !property.HasElements && !property.HasAttributes && IsLiteral(property.Value)),
                "ItemGroup" => group.Elements().All(item => !item.HasElements && string.IsNullOrWhiteSpace(item.Value) &&
                    item.Name.LocalName is "Compile" or "ProjectReference" && item.Attributes().All(attribute =>
                        IsLiteral(attribute.Value) && (attribute.Name == "Include" || item.Name.LocalName == "Compile" &&
                            (attribute.Name == "Exclude" || attribute.Name == "Remove")))),
                _ => false
            }));

        static bool IsLiteral(string value) => !value.Contains("$(", StringComparison.Ordinal) &&
            !value.Contains("@(", StringComparison.Ordinal) && !value.Contains("%(", StringComparison.Ordinal);
    }

    private static (HashSet<string> Declared, List<string> Generated) CollectProjectInputs(
        Project project,
        string relativePath,
        bool cpp,
        ProjectRootElement[] documents,
        ProjectBinding binding,
        InputContext context)
    {
        string[] fileItems = cpp ? [.. MSBuildPolicy.TrackedFileItemKinds, .. MSBuildPolicy.NativeFileItemKinds] : MSBuildPolicy.TrackedFileItemKinds;
        ValidateItemKinds(project, relativePath, cpp, fileItems, binding, context);
        var declared = CollectDeclaredInputs(project, documents, binding, context);
        var generated = CollectGeneratedInputs(project, fileItems, binding, context);
        return (declared, generated);
    }

    private static void ValidateItemKinds(
        Project project,
        string relativePath,
        bool cpp,
        string[] fileItems,
        ProjectBinding binding,
        InputContext context)
    {
        var unsupportedItems = project.AllEvaluatedItems
            .Where(item => !context.IsSdk(item.Xml.ContainingProject.FullPath) && !context.IsRestored(item.Xml.ContainingProject.FullPath))
            .Select(item => item.ItemType).Distinct(StringComparer.Ordinal)
            .Where(type => !fileItems.Contains(type, cpp ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal) && !binding.InputItems.ContainsKey(type) &&
                !binding.EvaluationItems.Contains(type, StringComparer.Ordinal) && type is not "PackageReference" and not "PackageVersion" and not "GlobalPackageReference" and not "ProjectReference" and not "InternalsVisibleTo" and not "Using" and not "FrameworkReference" and not "Reference" and not "AssemblyAttribute")
            .Order(StringComparer.Ordinal).ToArray();
        if (unsupportedItems.Length != 0)
        {
            throw new InvalidDataException("Graph sync item requires contract transfer in " + relativePath + ": " + string.Join(", ", unsupportedItems));
        }
    }

    private static HashSet<string> CollectDeclaredInputs(
        Project project,
        ProjectRootElement[] documents,
        ProjectBinding binding,
        InputContext context)
    {
        var (options, _, relative, isSdk, isRestored, isBoundReference, inventory) = context;
        var mappings = options.ResolvedMappings;
        var view = options.View;
        var root = options.Root;
        var taskInputs = documents.SelectMany(document => mappings.Inputs(document, relative(document.FullPath), binding)).ToArray();
        foreach (var document in documents.Where(document => document.Targets.Count != 0 || document.UsingTasks.Count != 0 ||
            document.Imports.Count != 0 || document.Children.OfType<ProjectSdkElement>().Any()))
        {
            inventory.CustomRestoreDocuments.TryAdd(relative(document.FullPath), 0);
        }
        var declared = new HashSet<string>(documents.Select(document => relative(document.FullPath)), StringComparer.Ordinal);
        options.GroupPlan?.ValidateProject(project, relative(project.FullPath), documents, relative, declared);
        foreach (var document in declared)
        {
            inventory.Definitions.TryAdd(document, 0);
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
                    inventory.EvaluationProducers.TryAdd(memberPath, 0);
                }
                else
                {
                    inventory.Definitions.TryAdd(memberPath, 0);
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
        return declared;
    }

    private static List<string> CollectGeneratedInputs(
        Project project,
        string[] fileItems,
        ProjectBinding binding,
        InputContext context)
    {
        var (options, sdkRoot, relative, isSdk, isRestored, _, inventory) = context;
        var view = options.View;
        var root = options.Root;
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
                inventory.CompilerSources.TryAdd(itemPath, 0);
            }
            else if (options.CompilePlaceholders && itemPath.EndsWith(".cs", StringComparison.Ordinal))
            {
                var mode = options.InferReferences ? "Reference inference" : "Compile membership";
                throw new InvalidDataException(mode + " requires Compile-only C# inputs: " + itemPath);
            }
            if (itemPath is GraphStarlarkEmitter.ContractName or GraphStarlarkEmitter.BuildName)
            {
                continue;
            }
            generated.Add(itemPath);
        }
        return generated;
    }
}
