using System.CommandLine;
using System.Text.Json;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Execution;

namespace RulesMSBuild.ProjectSync;

internal static class WorkspaceInit
{
    private sealed record Description(string Build, string[] Entries, bool HasPackages, string Command,
        bool HasTests, string? MappingPath, GraphMappings Mappings);

    internal static async Task Run(string root, string sdk, string[] args)
    {
        string[] outputs = ["graph.generated.json", "graph.generated.bzl", "BUILD.bazel"];
        foreach (var name in outputs.Append("BUILD"))
        {
            var target = Path.Combine(root, name);
            if (Path.Exists(target) || new FileInfo(target).LinkTarget is not null)
            {
                throw new InvalidDataException($"Refusing to replace {name}. For an initialized workspace run bazel run //:sync instead.");
            }
        }
        var description = Describe(root, sdk, args);
        var stage = Directory.CreateTempSubdirectory("msbuild-init-");
        try
        {
            File.WriteAllText(Path.Combine(stage.FullName, "BUILD.bazel"), description.Build);
            if (description.HasPackages)
            {
                await PreparePackages(root, sdk, outputs, stage.FullName, description);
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
                    PublicationRoot: stage.FullName));
                foreach (var name in outputs)
                {
                    File.Copy(Path.Combine(stage.FullName, name), Path.Combine(root, name), overwrite: false);
                }
            }
        }
        finally
        {
            stage.Delete(recursive: true);
        }
        Console.WriteLine($"Created {string.Join(", ", outputs)} for {description.Entries[0]}.");
        Console.WriteLine(description.Command);
        if (description.HasTests)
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

    internal static bool Refresh(string root, string sdk, bool packages)
    {
        var path = Path.Combine(root, "BUILD.bazel");
        if (!File.Exists(path))
        {
            return false;
        }
        var original = File.ReadAllText(path);
        if (!original.StartsWith(Marker, StringComparison.Ordinal))
        {
            return false;
        }
        var lines = original.Split('\n', 2);
        var header = lines[0][Marker.Length..].Split(' ', 2);
        if (lines.Length != 2 || header.Length != 2 || JsonSerializer.Deserialize<string[]>(header[1]) is not { } selection ||
            original != Stamp(lines[1], selection))
        {
            throw new InvalidDataException("Edited BUILD.bazel. Remove the ProjectSync selection comment to maintain targets manually.");
        }
        var description = Describe(root, sdk, selection);
        if (description.HasPackages != packages)
        {
            throw new InvalidDataException("Changing between a package-free workspace and NuGet requires an explicit package registration change.");
        }
        File.WriteAllText(path, description.Build);
        return true;
    }

    private static Description Describe(string root, string sdk, string[] args)
    {
        var selection = args;
        var (mappingPath, workspace, solutionValue, projectValue, testValues) = ParseSelection(args);
        var mappings = new GraphMappings(mappingPath is null ? null : Path.Combine(root, mappingPath));
        var solution = solutionValue is null ? null : WorkspaceView.Safe(solutionValue);
        var entries = new List<string>();
        if (projectValue is not null)
        {
            entries.Add(WorkspaceView.Safe(projectValue));
            foreach (var test in testValues)
            {
                entries.Add(WorkspaceView.Safe(test));
            }
        }
        var global = File.Exists(Path.Combine(root, "global.json"));
        if (global)
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "global.json")),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (json.RootElement.TryGetProperty("sdk", out var settings) && settings.TryGetProperty("version", out var pin) &&
                pin.GetString() != Path.GetFileName(sdk))
            {
                throw new InvalidDataException($"global.json requests {pin.GetString()} but Bazel selected {Path.GetFileName(sdk)}. Match the SDK declaration in MODULE.bazel before initializing.");
            }
        }
        Console.WriteLine($"Using registered SDK {Path.GetFileName(sdk)}");
        var properties = new Dictionary<string, string>(mappings.Properties, StringComparer.OrdinalIgnoreCase)
        {
            ["Configuration"] = "Release",
            ["ImportProjectExtensionProps"] = "false",
            ["ImportProjectExtensionTargets"] = "false"
        };
        using var collection = new ProjectCollection();
        var evaluationContext = EvaluationContext.Create(EvaluationContext.SharingPolicy.Shared);
        var loadedProjects = new Dictionary<string, Project>(StringComparer.Ordinal);
        var explicitSelection = entries.Count != 0;
        string[] candidates;
        using (SyncProfile.Measure("workspace-discovery"))
        {
            candidates = explicitSelection ? entries.ToArray() : (solution is null ? Discover(root) : SolutionEntries(root, solution)).Order(StringComparer.Ordinal).ToArray();
        }
        var unsupported = candidates.Where(path => Path.GetExtension(path) is not (".csproj" or ".fsproj" or ".vbproj")).ToArray();
        if (unsupported.Length != 0)
        {
            throw new ArgumentException($"Unsupported Init entries: {string.Join(", ", unsupported)}. " +
                "Use --project to select a workspace-relative .csproj, .fsproj or .vbproj with supported dependencies.");
        }
        GraphEntryProperties.Validate(candidates, mappings.EntryProperties, []);
        var applications = new List<string>();
        var tests = new List<string>();
        var options = new Dictionary<string, Dictionary<string, string>>();
        foreach (var path in candidates)
        {
            var fullPath = Path.Combine(root, path);
            var entryGlobals = GraphEntryProperties.For(path, properties, mappings.EntryProperties);
            var project = Project.FromFile(fullPath, new ProjectOptions
            {
                GlobalProperties = entryGlobals,
                ProjectCollection = collection,
                LoadSettings = ProjectLoadSettings.DoNotEvaluateElementsWithFalseCondition,
                EvaluationContext = evaluationContext
            });
            loadedProjects[ConfiguredProjectKey.Create(fullPath, entryGlobals)] = project;
            var executable = project.GetPropertyValue("OutputType") is "Exe" or "WinExe";
            var name = Path.GetFileNameWithoutExtension(path);
            var test = explicitSelection ? path != entries[0] : name == "Tests" || name.EndsWith(".Tests", StringComparison.Ordinal);
            var protocol = TestProtocol(project, path);
            if (protocol is not null)
            {
                if (explicitSelection && !test)
                {
                    throw new InvalidDataException($"Select {path} using --test or --workspace.");
                }
                test = true;
                options.Add(path, new()
                {
                    ["test_protocol"] = protocol
                });
            }
            else if (test && !executable)
            {
                throw new InvalidDataException($"Expected an executable test or a supported test adapter in {path}.");
            }
            if (test)
            {
                tests.Add(path);
            }
            else if (executable)
            {
                applications.Add(path);
            }
        }
        var libraries = new List<string>();
        if (workspace)
        {
            libraries.AddRange(candidates.Except(applications).Except(tests));
            entries.AddRange(applications);
            entries.AddRange(libraries);
            entries.AddRange(tests);
            if (entries.Count == 0)
            {
                throw new InvalidDataException("No supported projects in workspace");
            }
        }
        else if (!explicitSelection)
        {
            if (applications.Count == 1)
            {
                entries.Add(applications[0]);
                entries.AddRange(tests);
            }
            else if (candidates.Length == 1 && tests.Count == 0)
            {
                entries.Add(candidates[0]);
            }
            else
            {
                throw new InvalidDataException($"Found {applications.Count} apps among {candidates.Length} projects. Select an entry with --project App/App.csproj and optional --test Tests/Tests.csproj.");
            }
        }
        if (entries.Distinct(StringComparer.Ordinal).Count() != entries.Count)
        {
            throw new ArgumentException("Each project can be selected only once");
        }
        var hasPackages = HasPackages(root, entries, properties, mappings, collection, evaluationContext, loadedProjects);
        var build = RenderBuild(global, workspace, entries, applications, libraries, tests, mappingPath, options, hasPackages);
        var command = workspace ? "bazel build //:workspace" : applications.Count == 0 ? "bazel build //:app" : "bazel run //:app";
        return new Description(Stamp(build, selection), entries.ToArray(), hasPackages, command, tests.Count != 0, mappingPath, mappings);
    }

    private sealed record Selection(string? MappingPath, bool Workspace, string? Solution, string? Project, string[] Tests);

    private static Selection ParseSelection(string[] args)
    {
        var initCommand = CliHost.CreateRoot("Initialize a Bazel MSBuild workspace.");
        var mappingsOption = new Option<string[]>("--mappings") { DefaultValueFactory = _ => [] };
        var workspaceOption = new Option<bool>("--workspace");
        var solutionOption = new Option<string?>("--solution");
        var projectOption = new Option<string?>("--project");
        var testOption = new Option<string[]>("--test") { DefaultValueFactory = _ => [] };
        initCommand.Add(mappingsOption);
        initCommand.Add(workspaceOption);
        initCommand.Add(solutionOption);
        initCommand.Add(projectOption);
        initCommand.Add(testOption);

        var parsed = initCommand.Parse(args, CliHost.Parser);
        if (parsed.Errors.Count > 0)
        {
            throw new ArgumentException("Usage: bazel run @rules_msbuild//:init -- [--mappings mappings.json] [--workspace | --solution Example.slnx | --project App/App.csproj [--test Tests/Tests.csproj ...]]");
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
        var projectValue = parsed.GetValue(projectOption);
        var testValues = parsed.GetValue(testOption) ?? [];
        var modeCount = (workspaceFlag ? 1 : 0) + (solutionValue is not null ? 1 : 0) + (projectValue is not null ? 1 : 0);
        if (modeCount > 1 || (testValues.Length > 0 && projectValue is null))
        {
            throw new ArgumentException("Usage: bazel run @rules_msbuild//:init -- [--mappings mappings.json] [--workspace | --solution Example.slnx | --project App/App.csproj [--test Tests/Tests.csproj ...]]");
        }
        var workspace = workspaceFlag || solutionValue is not null;
        return new(mappingPath, workspace, solutionValue, projectValue, testValues);
    }

    private static string RenderBuild(bool global, bool workspace, List<string> entries, List<string> applications, List<string> libraries,
        List<string> tests, string? mappingPath, Dictionary<string, Dictionary<string, string>> options, bool hasPackages)
    {
        var build = """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_app")
            load(":graph.generated.bzl", "app_graph")

            """ + "\n";
        if (global)
        {
            build += "exports_files([\"global.json\"])\n\n";
        }
        if (workspace)
        {
            build = build.Replace("msbuild_app", "msbuild_workspace", StringComparison.Ordinal);
            build += "msbuild_workspace(\n    name = \"workspace\",\n    graph = app_graph,\n";
            var used = new HashSet<string>(["workspace", "sync", "graph", "graph_runner", "tests", "explain", "update", "update_packages", "profile", "upgrade", "publish_graph", "publish_graph_runner"]);
            foreach (var (kind, paths) in new[] { ("apps", applications), ("libraries", libraries), ("tests", tests) })
            {
                var targets = new Dictionary<string, string>();
                foreach (var path in paths)
                {
                    var stem = new string(Path.GetFileNameWithoutExtension(path).ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray());
                    var label = stem == "tests" ? "project_tests" : stem;
                    if (!used.Add(label) || kind == "apps" && !used.Add(label + "_publish"))
                    {
                        throw new InvalidDataException($"Conflicting target {label} for {path}. Use explicit msbuild_workspace labels.");
                    }
                    targets.Add(label, path);
                }
                if (targets.Count > 0)
                {
                    build += $"    {kind} = {StarlarkLiteral.Serialize(targets)},\n";
                }
            }
        }
        else
        {
            build += "msbuild_app(\n    name = \"app\",\n    graph = app_graph,\n";
            if (applications.Count == 0)
            {
                build += "    library = True,\n";
            }
            build += $"    project = {StarlarkLiteral.Serialize(entries[0])},\n";
            if (tests.Count != 0)
            {
                build += $"    tests = {StarlarkLiteral.Serialize(tests)},\n";
            }
        }
        if (mappingPath is not null)
        {
            build += $"    mappings = {StarlarkLiteral.Serialize(mappingPath)},\n";
        }
        if (options.Count > 0)
        {
            build += $"    test_options = {StarlarkLiteral.Serialize(options)},\n";
        }
        if (hasPackages)
        {
            build += "    package_lock = \"@nuget//:packages\",\n";
        }
        build += ")\n";
        return build;
    }

    private static string? TestProtocol(Project project, string path)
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
        Dictionary<string, Project> loadedProjects)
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
        var graph = new Microsoft.Build.Graph.ProjectGraph(entries.Select(path =>
            new Microsoft.Build.Graph.ProjectGraphEntryPoint(Path.Combine(root, path),
                GraphEntryProperties.For(path, properties, mappings.EntryProperties))), collection, (path, globals, projCollection) =>
            {
                if (loadedProjects.TryGetValue(ConfiguredProjectKey.Create(path, globals), out var existing))
                {
                    return existing.CreateProjectInstance();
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

    private static async Task PreparePackages(string root, string sdk, string[] outputs, string stage, Description description)
    {
        const string registration = """

            nuget = use_extension("@rules_msbuild//msbuild:nuget.bzl", "nuget")
            nuget.lock(name = "nuget", lockfile = "//:nuget.lock.json")
            use_repo(nuget, "nuget")
            """;
        var module = Path.Combine(root, "MODULE.bazel");
        var original = File.ReadAllText(module);
        if (original.Contains("nuget.bzl", StringComparison.Ordinal) || File.Exists(Path.Combine(root, "nuget.lock.json")))
        {
            throw new InvalidDataException("Existing NuGet declarations detected. Use explicit package_lock and sync.");
        }
        NuGetConfigs.RequireRoot(root);
        Console.WriteLine("Resolving PackageReference dependencies using workspace NuGet.Config");
        var sdkRoot = Path.GetDirectoryName(Path.GetDirectoryName(sdk))!;
        var entries = description.Entries;
        string[] mappingArgs = description.MappingPath is null ? [] : ["--mappings", description.MappingPath];
        await NuGetUpdate.Run([root, sdkRoot, .. entries, "--sdk-version", Path.GetFileName(sdk), .. mappingArgs],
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
                    PublicationRoot: stage));
                foreach (var name in outputs)
                {
                    products.Add(Path.Combine(root, name), File.ReadAllText(Path.Combine(stage, name)));
                }
                foreach (var path in products.Keys)
                {
                    if (Path.Exists(path) || new FileInfo(path).LinkTarget is not null)
                    {
                        throw new InvalidDataException("Refusing to replace " + Path.GetRelativePath(root, path));
                    }
                }
                products.Add(module, original + "\n" + registration + "\n");
            });
    }

    private static IEnumerable<string> SolutionEntries(string root, string solution)
    {
        GraphSolutions.Validate(root, [solution], []);
        if (!GraphSolutions.IsSolution(solution))
        {
            throw new ArgumentException("Use --solution with a .sln or .slnx file");
        }
        var model = Microsoft.Build.Construction.SolutionFile.Parse(Path.Combine(root, solution));
        foreach (var item in model.ProjectsInOrder)
        {
            if (item.ProjectType != Microsoft.Build.Construction.SolutionProjectType.SolutionFolder)
            {
                yield return WorkspaceView.Safe(Path.GetRelativePath(root, item.AbsolutePath).Replace('\\', '/'));
            }
        }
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
