using System.CommandLine;
using System.Text.Json;
using Microsoft.Build.Construction;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Execution;
using Microsoft.Build.Graph;

namespace RulesMSBuild.ProjectSync;

internal static class WorkspaceInit
{
    private sealed record Description(string[] Entries, bool HasPackages, string Command, Targets Targets,
        string? MappingPath, GraphMappings Mappings);

    // Bazel needs a root package to resolve dotnet.sdk(global_json = "//:global.json")
    // before Init can run. Only consume the exact export that Init emits itself.
    private static bool IsSdkExport(string path) =>
        Path.GetFileName(path) == "BUILD.bazel" && File.Exists(path) && new FileInfo(path).LinkTarget is null &&
        File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "global.json")) &&
        File.ReadAllText(path).Trim() == """exports_files(["global.json"])""";

    internal static async Task Run(string root, string sdk, string[] args)
    {
        string[] outputs = ["graph.generated.json", "graph.generated.bzl", "BUILD.bazel"];
        foreach (var name in outputs.Append("BUILD"))
        {
            var target = Path.Combine(root, name);
            if ((Path.Exists(target) || new FileInfo(target).LinkTarget is not null) && !IsSdkExport(target))
            {
                throw new InvalidDataException($"Refusing to replace {name}. For an initialized workspace run bazel run //:sync instead.");
            }
        }
        var global = WorkspaceSdk.ValidateIfPresent(root, Path.GetFileName(sdk));
        var selection = ParseSelection(args);
        var description = Describe(root, selection);
        var stage = Directory.CreateTempSubdirectory("msbuild-init-");
        try
        {
            void WriteBuild(EvaluatedGraph evaluated)
            {
                if (selection.Entry is not null)
                {
                    DiscoverGraph(evaluated, description.Targets);
                }
                var build = RenderBuild(global, selection, description.Targets, description.HasPackages);
                File.WriteAllText(Path.Combine(stage.FullName, "BUILD.bazel"), build);
            }
            if (description.HasPackages)
            {
                await PreparePackages(root, sdk, outputs, stage.FullName, description, WriteBuild);
            }
            else
            {
                using var view = WorkspaceView.Create(root, null, null);
                GraphGenerator.Run(new SyncOptions(
                    Root: view.Root,
                    Sdk: sdk,
                    Entries: description.Entries,
                    Check: false,
                    OutputRoot: root,
                    View: view,
                    Mappings: description.Mappings,
                    PublicationRoot: stage.FullName), WriteBuild);
                foreach (var name in outputs)
                {
                    var target = Path.Combine(root, name);
                    File.Move(Path.Combine(stage.FullName, name), target, overwrite: IsSdkExport(target));
                }
            }
        }
        finally
        {
            stage.Delete(recursive: true);
        }
        Console.WriteLine($"Created {string.Join(", ", outputs)} for {description.Entries[0]}.");
        Console.WriteLine(description.Command);
        if (description.Targets.Tests.Count != 0)
        {
            Console.WriteLine("bazel test //:tests");
        }
    }

    private const string Marker = "# ProjectSync selection ";

    private static string Stamp(string build, string[] selection)
    {
        var data = JsonSerializer.Serialize(selection) + "\n" + build;
        return Marker + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(data))) + " " + data;
    }

    private static Selection? ReadSelection(string root, bool stageUpdate = false)
    {
        var path = Path.Combine(root, "BUILD.bazel");
        if (!File.Exists(path))
        {
            return null;
        }
        var original = File.ReadAllText(path);
        if (!original.StartsWith(Marker, StringComparison.Ordinal))
        {
            return null;
        }
        var lines = original.Split('\n', 2);
        var header = lines[0][Marker.Length..].Split(' ', 2);
        if (lines.Length != 2 || header.Length != 2 || JsonSerializer.Deserialize<string[]>(header[1]) is not { } selection ||
            original != Stamp(lines[1], selection))
        {
            throw new InvalidDataException("Edited BUILD.bazel. Remove the ProjectSync selection comment to maintain targets manually.");
        }
        var parsed = ParseSelection(selection);
        // Older stamped solution workspaces used their listed projects as roots.
        // Upgrade the disposable copy before either NuGet or Sync reads its BUILD.
        if (stageUpdate && parsed.Entry is { } entry && !lines[1].Contains("\n    entry = ", StringComparison.Ordinal))
        {
            var call = lines[1].Replace("msbuild_workspace(\n", $"msbuild_workspace(\n    entry = {StarlarkLiteral.Serialize(entry)},\n", StringComparison.Ordinal);
            File.WriteAllText(path, Stamp(call, selection));
        }
        return parsed;
    }

    internal static bool Refresh(string root, string sdk, bool packages, out bool refreshGraph)
    {
        var global = WorkspaceSdk.ValidateIfPresent(root, Path.GetFileName(sdk));
        var selection = ReadSelection(root, stageUpdate: true);
        refreshGraph = selection?.Entry is not null;
        if (selection is null)
        {
            return false;
        }
        if (refreshGraph)
        {
            // Sync evaluates the selected graph with the updated SDK and locked packages.
            return true;
        }
        var description = Describe(root, selection);
        if (description.HasPackages != packages)
        {
            throw new InvalidDataException("Changing between a package-free workspace and NuGet requires an explicit package registration change.");
        }
        var build = RenderBuild(global, selection, description.Targets, packages);
        File.WriteAllText(Path.Combine(root, "BUILD.bazel"), build);
        return true;
    }

    internal static void RefreshGraph(string root, EvaluatedGraph evaluated)
    {
        var selection = ReadSelection(root);
        if (selection?.Entry is null || !evaluated.Entries.SequenceEqual([selection.Entry]))
        {
            throw new InvalidDataException("Expected Sync for the selected solution or Traversal entry");
        }
        var targets = new Targets();
        DiscoverGraph(evaluated, targets);
        var build = RenderBuild(File.Exists(Path.Combine(root, "global.json")), selection, targets, evaluated.PackageBuild);
        File.WriteAllText(Path.Combine(root, "BUILD.bazel"), build);
    }

    private static Description Describe(string root, Selection selection)
    {
        var (_, mappingPath, workspace, entry, projectValue, testValues) = selection;
        var mappings = new GraphMappings(mappingPath is null ? null : Path.Combine(root, mappingPath));
        var entries = new List<string>();
        if (projectValue is not null)
        {
            entries.Add(WorkspaceView.Safe(projectValue));
            foreach (var test in testValues)
            {
                entries.Add(WorkspaceView.Safe(test));
            }
        }
        var properties = new Dictionary<string, string>(mappings.Properties, StringComparer.OrdinalIgnoreCase)
        {
            ["Configuration"] = "Release",
            ["ImportProjectExtensionProps"] = "false",
            ["ImportProjectExtensionTargets"] = "false"
        };
        using var collection = new ProjectCollection();
        var evaluationContext = EvaluationContext.Create(EvaluationContext.SharingPolicy.Shared);
        var loadedProjects = new Dictionary<string, ProjectInstance>(StringComparer.Ordinal);
        if (entry is not null)
        {
            GraphEntryProperties.Validate([entry], mappings.EntryProperties, []);
            // Traversal itself is a package SDK. Resolve it before the first ProjectGraph evaluation.
            var packages = !GraphSolutions.Validate(root, [entry], properties.Keys) ||
                HasPackages(root, [entry], properties, mappings, collection, evaluationContext, loadedProjects);
            return new Description([entry], packages, "bazel build //:workspace", new Targets(), mappingPath, mappings);
        }
        var explicitSelection = entries.Count != 0;
        var candidates = explicitSelection ? entries.ToArray() : Discover(root).Order(StringComparer.Ordinal).ToArray();
        ValidateProjectTypes(candidates);
        GraphEntryProperties.Validate(candidates, mappings.EntryProperties, []);
        var targets = new Targets();
        foreach (var path in candidates)
        {
            var fullPath = Path.Combine(root, path);
            var entryGlobals = GraphEntryProperties.For(path, properties, mappings.EntryProperties);
            var project = ProjectInstance.FromFile(fullPath, new ProjectOptions
            {
                GlobalProperties = entryGlobals,
                ProjectCollection = collection,
                LoadSettings = ProjectLoadSettings.DoNotEvaluateElementsWithFalseCondition,
                EvaluationContext = evaluationContext
            });
            loadedProjects[ConfiguredProjectKey.Create(fullPath, entryGlobals)] = project;
            targets.Add(path, Kind(project, path), explicitSelection ? path != entries[0] : null);
        }
        if (workspace)
        {
            entries.AddRange(targets.Apps);
            entries.AddRange(targets.Libraries);
            entries.AddRange(targets.Tests);
            if (entries.Count == 0)
            {
                throw new InvalidDataException("No supported projects in workspace");
            }
        }
        else if (!explicitSelection)
        {
            if (targets.Apps.Count == 1)
            {
                entries.Add(targets.Apps[0]);
                entries.AddRange(targets.Tests);
                targets.Libraries.Clear();
            }
            else if (candidates.Length == 1 && targets.Tests.Count == 0)
            {
                entries.Add(candidates[0]);
            }
            else
            {
                throw new InvalidDataException($"Found {targets.Apps.Count} apps among {candidates.Length} projects. Select an entry with --project App/App.csproj and optional --test Tests/Tests.csproj.");
            }
        }
        if (entries.Distinct(StringComparer.Ordinal).Count() != entries.Count)
        {
            throw new ArgumentException("Each project can be selected only once");
        }
        var hasPackages = HasPackages(root, entries, properties, mappings, collection, evaluationContext, loadedProjects);
        var command = workspace ? "bazel build //:workspace" : targets.Apps.Count == 0 ? "bazel build //:app" : "bazel run //:app";
        return new Description(entries.ToArray(), hasPackages, command, targets, mappingPath, mappings);
    }

    private static void ValidateProjectTypes(IEnumerable<string> candidates)
    {
        var unsupported = candidates.Where(path => Path.GetExtension(path) is not (".csproj" or ".fsproj" or ".vbproj")).ToArray();
        if (unsupported.Length != 0)
        {
            throw new ArgumentException($"Unsupported Init entries: {string.Join(", ", unsupported)}. " +
                "Use --project to select a workspace-relative .csproj, .fsproj or .vbproj with supported dependencies.");
        }
    }

    private static void DiscoverGraph(EvaluatedGraph evaluated, Targets targets)
    {
        // Classify only configured outputs. Nested coordinators and multi-target
        // outer builds do not represent additional public targets.
        var projects = evaluated.Graph.ProjectNodes.Select(node => node.ProjectInstance)
            .Where(GraphProjectKind.HasAssembly)
            .GroupBy(project => evaluated.Relative(project.FullPath), StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal);
        foreach (var group in projects)
        {
            var path = group.Key;
            var kinds = group.Select(project => Kind(project, path)).Distinct().ToArray();
            if (kinds.Length != 1)
            {
                throw new InvalidDataException("Inconsistent output types or test protocols across configurations of " + path);
            }
            targets.Add(path, kinds[0], null);
        }
        if (targets.Apps.Count + targets.Libraries.Count + targets.Tests.Count == 0)
        {
            if (evaluated.Solution)
            {
                // An empty graph has no paths to diagnose. Consult the solution only
                // for this error, never to select or classify workspace targets.
                var solution = SolutionFile.Parse(Path.Combine(evaluated.Root, evaluated.Entry));
                ValidateProjectTypes(solution.ProjectsInOrder
                    .Where(item => item.ProjectType != SolutionProjectType.SolutionFolder)
                    .Select(item => evaluated.Relative(item.AbsolutePath)));
            }
            throw new InvalidDataException("No supported projects in workspace");
        }
    }

    private static (bool Executable, string? Protocol) Kind(ProjectInstance project, string path) =>
        (project.GetPropertyValue("OutputType") is "Exe" or "WinExe", TestProtocol(project, path));

    private sealed class Targets
    {
        internal List<string> Apps { get; } = [];
        internal List<string> Libraries { get; } = [];
        internal List<string> Tests { get; } = [];
        internal Dictionary<string, Dictionary<string, object>> Options { get; } = [];

        internal void Add(string path, (bool Executable, string? Protocol) kind, bool? explicitTest)
        {
            var (executable, protocol) = kind;
            var test = explicitTest ?? IsTestName(path);
            if (protocol is not null)
            {
                if (explicitTest == false)
                {
                    throw new InvalidDataException($"Select {path} using --test or --workspace.");
                }
                test = true;
                Options.Add(path, new()
                {
                    ["test_protocol"] = protocol
                });
                if (protocol == "vstest")
                {
                    Options[path]["test_runner"] = VstestRunner();
                }
            }
            else if (test && !executable)
            {
                throw new InvalidDataException($"Expected an executable test or a supported test adapter in {path}.");
            }
            if (test)
            {
                Tests.Add(path);
            }
            else if (executable)
            {
                Apps.Add(path);
            }
            else
            {
                Libraries.Add(path);
            }
        }
    }

    private sealed record Selection(string[] Args, string? MappingPath, bool Workspace, string? Entry, string? Project, string[] Tests);

    private static Selection ParseSelection(string[] args)
    {
        var initCommand = CliHost.CreateRoot("Initialize a Bazel MSBuild workspace.");
        var mappingsOption = new Option<string[]>("--mappings") { DefaultValueFactory = _ => [] };
        var workspaceOption = new Option<bool>("--workspace");
        var solutionOption = new Option<string?>("--solution");
        var traversalOption = new Option<string?>("--traversal");
        var projectOption = new Option<string?>("--project");
        var testOption = new Option<string[]>("--test") { DefaultValueFactory = _ => [] };
        initCommand.Add(mappingsOption);
        initCommand.Add(workspaceOption);
        initCommand.Add(solutionOption);
        initCommand.Add(traversalOption);
        initCommand.Add(projectOption);
        initCommand.Add(testOption);

        const string usage = "Usage: bazel run @rules_msbuild//:init -- [--mappings mappings.json] [--workspace | --solution Example.slnx | --traversal dirs.proj | --project App/App.csproj [--test Tests/Tests.csproj ...]]";
        var parsed = initCommand.Parse(args, CliHost.Parser);
        if (parsed.Errors.Count > 0)
        {
            throw new ArgumentException(usage);
        }

        var mappingValues = parsed.GetValue(mappingsOption) ?? [];
        if (mappingValues.Length > 1)
        {
            throw new ArgumentException("Specify --mappings once with a workspace-relative JSON file");
        }
        string? mappingPath = null;
        if (mappingValues.Length == 1)
        {
            mappingPath = WorkspaceView.Safe(mappingValues[0]);
            if (!mappingPath.EndsWith(".json", StringComparison.Ordinal) || mappingPath.Contains(':') || mappingPath.StartsWith('@'))
            {
                throw new ArgumentException("Expected a workspace-relative .json mapping file");
            }
        }

        var workspaceFlag = parsed.GetValue(workspaceOption);
        var solutionValue = parsed.GetValue(solutionOption);
        var traversalValue = parsed.GetValue(traversalOption);
        var projectValue = parsed.GetValue(projectOption);
        var testValues = parsed.GetValue(testOption) ?? [];
        var modeCount = (workspaceFlag ? 1 : 0) + (solutionValue is not null ? 1 : 0) + (traversalValue is not null ? 1 : 0) + (projectValue is not null ? 1 : 0);
        if (modeCount > 1 || (testValues.Length > 0 && projectValue is null))
        {
            throw new ArgumentException(usage);
        }
        if (solutionValue is not null && !GraphSolutions.IsSolution(solutionValue))
        {
            throw new ArgumentException("Use --solution with a .sln or .slnx file");
        }
        if (traversalValue is not null && !traversalValue.EndsWith(".proj", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Use --traversal with a .proj file");
        }
        var entry = (solutionValue ?? traversalValue) is { } path ? WorkspaceView.Safe(path) : null;
        return new(args, mappingPath, workspaceFlag || entry is not null, entry, projectValue, testValues);
    }

    private static string RenderBuild(bool global, Selection selection, Targets targets, bool hasPackages)
    {
        var (_, mappingPath, workspace, entry, _, _) = selection;
        var build = """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_workspace")
            load(":graph.generated.bzl", "app_graph")

            """ + "\n";
        if (global)
        {
            build += "exports_files([\"global.json\"])\n\n";
        }
        build += "msbuild_workspace(\n    name = \"workspace\",\n    graph = app_graph,\n";
        var used = new HashSet<string>(["workspace", "sync", "graph", "graph_runner", "graph_restore", "graph_sources",
            "graph_partition_restore", "tests", "explain", "update", "update_packages", "upgrade"]);
        if (targets.Apps.Count != 0)
        {
            used.UnionWith(["publish_graph", "publish_graph_runner", "publish_graph_restore", "publish_graph_sources"]);
        }
        void Reserve(string label, string path)
        {
            if (label.StartsWith("graph__", StringComparison.Ordinal) || !used.Add(label))
            {
                throw new InvalidDataException($"Conflicting target {label} for {path}. Use explicit msbuild_workspace labels.");
            }
        }
        foreach (var (kind, paths) in new[] { ("apps", targets.Apps), ("libraries", targets.Libraries), ("tests", targets.Tests) })
        {
            var labels = new Dictionary<string, string>();
            foreach (var path in paths)
            {
                var label = !workspace && kind != "tests" ? "app" : TargetName(path);
                Reserve(label, path);
                if (kind == "apps")
                {
                    Reserve(label + "_publish", path);
                }
                labels.Add(label, path);
            }
            if (labels.Count > 0)
            {
                build += $"    {kind} = {StarlarkLiteral.Serialize(labels)},\n";
            }
        }
        if (entry is not null)
        {
            build += $"    entry = {StarlarkLiteral.Serialize(entry)},\n";
        }
        if (mappingPath is not null)
        {
            build += $"    mappings = {StarlarkLiteral.Serialize(mappingPath)},\n";
        }
        if (targets.Options.Count > 0)
        {
            build += $"    test_options = {StarlarkLiteral.Serialize(targets.Options)},\n";
        }
        if (hasPackages)
        {
            build += "    package_lock = \"@nuget//:packages\",\n";
        }
        build += ")\n";
        return Stamp(build, selection.Args);
    }

    private static string TargetName(string path)
    {
        var stem = new string(Path.GetFileNameWithoutExtension(path).ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray());
        return stem == "tests" ? "project_tests" : stem;
    }

    internal static bool IsTestName(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        return name == "Tests" || name.EndsWith(".Tests", StringComparison.Ordinal);
    }

    // The runner's path is part of the package layout, not the target framework.
    // Other layouts can be selected explicitly in a handwritten test_runner.
    internal const string RunnerId = "Microsoft.TestPlatform.CLI";
    internal const string RunnerVersion = "18.13.0";

    internal static Dictionary<string, string> VstestRunner() => new()
    {
        [$"@nuget//:{RunnerId.ToLowerInvariant()}__{RunnerVersion}"] = "contentFiles/any/net10.0/vstest.console.dll"
    };

    internal static string? TestProtocol(ProjectInstance project, string path)
    {
        bool Enabled(string name) => project.GetPropertyValue(name).Equals("true", StringComparison.OrdinalIgnoreCase);
        var packages = project.GetItems("PackageReference").Select(item => item.EvaluatedInclude).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (Enabled("UseMicrosoftTestingPlatformRunner") || Enabled("EnableMSTestRunner") || packages.Contains("xunit.v3.mtp-v2"))
        {
            return "mtp";
        }
        if (packages.Contains("Microsoft.NET.Test.Sdk"))
        {
            if (packages.Overlaps(["xunit.runner.visualstudio", "NUnit3TestAdapter", "MSTest.TestAdapter"]))
            {
                var runner = project.GetItems("PackageReference").SingleOrDefault(item => item.EvaluatedInclude.Equals(RunnerId, StringComparison.OrdinalIgnoreCase));
                if (runner is null || GraphEvaluation.PackageVersion(project, runner) != RunnerVersion)
                {
                    throw new InvalidDataException($"Add a PackageReference for {RunnerId} {RunnerVersion} to {path} or declare test_runner manually.");
                }
                return "vstest";
            }
            throw new InvalidDataException($"Add xunit.runner.visualstudio, NUnit3TestAdapter or MSTest.TestAdapter to {path}, or configure an explicit test adapter.");
        }
        if (Enabled("IsTestProject"))
        {
            throw new InvalidDataException($"Missing Microsoft.NET.Test.Sdk or Microsoft.Testing.Platform runner in {path}.");
        }
        return null;
    }

    private static bool HasPackages(
        string root,
        List<string> entries,
        Dictionary<string, string> properties,
        GraphMappings mappings,
        ProjectCollection collection,
        EvaluationContext evaluationContext,
        Dictionary<string, ProjectInstance> loadedProjects)
    {
        var needsGraph = false;
        foreach (var entry in entries)
        {
            var fullPath = Path.Combine(root, entry);
            var entryGlobals = GraphEntryProperties.For(entry, properties, mappings.EntryProperties);
            if (loadedProjects.TryGetValue(ConfiguredProjectKey.Create(fullPath, entryGlobals), out var loaded))
            {
                if (loaded.GetItems("PackageReference").Count != 0)
                {
                    return true;
                }
                // Outer builds can hide references conditioned on an inner TargetFramework.
                if (loaded.GetItems("ProjectReference").Count != 0 ||
                    loaded.GetPropertyValue("TargetFrameworks").Length != 0 ||
                    loaded.GetPropertyValue("IsCrossTargetingBuild").Equals("true", StringComparison.OrdinalIgnoreCase))
                {
                    needsGraph = true;
                }
            }
            else
            {
                needsGraph = true;
            }
        }
        if (!needsGraph)
        {
            return false;
        }
        var graph = new ProjectGraph(entries.Select(path =>
            new ProjectGraphEntryPoint(Path.Combine(root, path),
                GraphEntryProperties.For(path, properties, mappings.EntryProperties))), collection, (path, globals, projCollection) =>
            {
                if (loadedProjects.TryGetValue(ConfiguredProjectKey.Create(path, globals), out var existing))
                {
                    return existing;
                }
                try
                {
                    return ProjectInstance.FromFile(path, new ProjectOptions
                    {
                        GlobalProperties = globals,
                        ProjectCollection = projCollection,
                        LoadSettings = ProjectLoadSettings.DoNotEvaluateElementsWithFalseCondition,
                        EvaluationContext = evaluationContext
                    });
                }
                catch (InvalidProjectFileException error) when (CppHelperBinding.IsNativeProject(path))
                {
                    // ProjectGraph replaces the import diagnostic with the parent edge.
                    Console.Error.WriteLine(error.Message);
                    throw;
                }
            });
        return graph.ProjectNodes.Any(node => node.ProjectInstance.GetItems("PackageReference").Count != 0);
    }

    private static async Task PreparePackages(string root, string sdk, string[] outputs, string stage, Description description, Action<EvaluatedGraph> writeBuild)
    {
        const string registration = """

            nuget = use_extension("@rules_msbuild//msbuild:extensions.bzl", "nuget")
            nuget.lock(name = "nuget", lockfile = "//:nuget.lock.json")
            use_repo(nuget, "nuget")
            """;
        var module = Path.Combine(root, "MODULE.bazel");
        var original = File.ReadAllText(module);
        if (original.Contains("nuget.bzl", StringComparison.Ordinal) ||
            original.Contains("nuget.lock(", StringComparison.Ordinal) ||
            File.Exists(Path.Combine(root, "nuget.lock.json")))
        {
            throw new InvalidDataException("Existing NuGet declarations detected. Use explicit package_lock and sync.");
        }
        NuGetConfigs.RequireRoot(root);
        Console.WriteLine("Resolving PackageReference dependencies using workspace NuGet.Config");
        var sdkRoot = Path.GetDirectoryName(Path.GetDirectoryName(sdk))!;
        var entries = description.Entries;
        string[] mappingArgs = description.MappingPath is null ? [] : ["--mappings", description.MappingPath];
        await NuGetUpdate.Run([root, sdkRoot, .. entries, "--sdk-version", Path.GetFileName(sdk), "--no-http-cache", .. mappingArgs],
            update =>
            {
                var (workspace, packageRoot, packages, products) = update;
                var archives = packages.Select(package =>
                {
                    var id = package.id.ToLowerInvariant();
                    var path = $"{id}/{package.version}/{id}.{package.version}.nupkg";
                    return new SyncPackage(package.id, package.version, path, Archive: true);
                }).ToArray();
                using var view = WorkspaceView.CreateBound(workspace, new SyncInputs([], archives, "@nuget//:packages"), new Runfiles(packageRoot), WorkspaceStagingMode.PackageCopy);
                GraphGenerator.Run(new SyncOptions(
                    Root: view.Root,
                    Sdk: sdk,
                    Entries: entries,
                    Check: false,
                    OutputRoot: workspace,
                    View: view,
                    PackageBuild: true,
                    Mappings: description.Mappings,
                    ResolveReferences: true,
                    PublicationRoot: stage), writeBuild);
                foreach (var name in outputs)
                {
                    products.Add(Path.Combine(root, name), File.ReadAllText(Path.Combine(stage, name)));
                }
                foreach (var path in products.Keys)
                {
                    if ((Path.Exists(path) || new FileInfo(path).LinkTarget is not null) && !IsSdkExport(path))
                    {
                        throw new InvalidDataException("Refusing to replace " + Path.GetRelativePath(root, path));
                    }
                }
                products.Add(module, original + "\n" + registration + "\n");
            });
    }

    private static IEnumerable<string> Discover(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if (item.Name.StartsWith('.') || item.Name.StartsWith("bazel-", StringComparison.Ordinal) || item.LinkTarget is not null)
                {
                    continue;
                }
                if (item is DirectoryInfo)
                {
                    if (!MSBuildPolicy.IsIgnoredWorkspaceEntry(item.Name, isDirectory: true) && item.Name != "node_modules")
                    {
                        pending.Push(item.FullName);
                    }
                }
                else if (item.Extension is ".csproj" or ".fsproj" or ".vbproj")
                {
                    yield return WorkspaceView.Safe(Path.GetRelativePath(root, item.FullName).Replace('\\', '/'));
                }
            }
        }
    }
}
