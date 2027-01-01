using System.Text.Json;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Globbing;

namespace RulesMSBuild.ProjectSync;

// Evaluate each project configuration once, independent of the number of directories visited by a generator.
// Keep the evaluated direct edges (including Traversal globs) before graph expansion.
internal sealed class WorkspaceInspection
{
    internal sealed record Diagnostic(string Path, string Code, string Message);

    internal sealed record Entry(string Path)
    {
        public required string Sdk
        {
            get; init;
        }
        public required string TargetFramework
        {
            get; init;
        }
        public required string TargetFrameworks
        {
            get; init;
        }
        public required string OutputType
        {
            get; init;
        }
        public required string AssemblyName
        {
            get; init;
        }
        public string? OutputPath
        {
            get; init;
        }
        public Dictionary<string, string>? OutputPaths
        {
            get; init;
        }
        public bool PublishAot
        {
            get; init;
        }
        public bool IsTraversal
        {
            get; init;
        }
        public required string[] ProjectReferences
        {
            get; init;
        }
        public required string[] OwnedSources
        {
            get; init;
        }
        public required string[] SharedSources
        {
            get; init;
        }
        public bool HasPackages
        {
            get; init;
        }
        public string? TestProtocol
        {
            get; init;
        }
        public Dictionary<string, string>? TestRunner => TestProtocol == "vstest" ? WorkspaceInit.VstestRunner() : null;
        public string[] TestAdapters { get; init; } = [];
        public string? TestCoverage
        {
            get; init;
        }
        public string? TestCoverageCollector
        {
            get; init;
        }
        public bool RequiresFullSync
        {
            get; init;
        }
        public bool RequiresWholeGraph
        {
            get; init;
        }
    }

    public SortedDictionary<string, List<Entry>> Directories { get; } = new(StringComparer.Ordinal);
    // The outer build and multiple inner builds may report the same issue.
    public HashSet<Diagnostic> Diagnostics { get; } = [];

    private HashSet<string>? packages;

    private static bool IsManagedProject(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".csproj" or ".fsproj" or ".vbproj";

    internal static void Run(string root, string sdk, string output, string[] excludes, string[] archives, string configuration)
    {
        var inspection = new WorkspaceInspection();
        var destination = Path.GetFullPath(output, root);
        if (new FileInfo(destination).LinkTarget is not null)
        {
            throw new InvalidDataException("Refusing to overwrite an inspection output symlink");
        }
        destination = WorkspaceView.PhysicalPath(destination);
        var patterns = excludes.Select(pattern =>
        {
            // Validate the relative path without treating glob operators as Windows filename characters.
            var glob = pattern.TrimEnd('/');
            WorkspaceView.Safe(glob.Replace('*', '_').Replace('?', '_'));
            return MSBuildGlob.Parse(root, glob);
        }).ToArray();
        var projects = new List<string>();
        var temporary = Directory.CreateTempSubdirectory("msbuild-inspect-");
        var stage = WorkspaceView.PhysicalPath(temporary.FullName);
        try
        {
            // Never let the package SDK resolver consult the developer's NuGet.Config,
            // write under the source tree, or observe an excluded glob member.
            bool Skip(string file, FileAttributes attributes)
            {
                var name = Path.GetFileName(file);
                if (RelativePathComponents.NativeComparer.Equals(file, destination) || RelativePathComponents.NativeComparer.Equals(file, stage) ||
                    name is ".package-source" or ".cli" or "node_modules" ||
                    name.StartsWith("bazel-", StringComparison.Ordinal) || patterns.Any(pattern => pattern.IsMatch(file)) ||
                    (attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
                if ((attributes & FileAttributes.Directory) == 0 && (IsManagedProject(name) || name.EndsWith(".proj", StringComparison.OrdinalIgnoreCase)))
                {
                    projects.Add(RelativePathComponents.LogicalRelative(root, file));
                }
                return false;
            }
            WorkspaceView.CopyWorkspaceEntries(root, stage,
                OperatingSystem.IsWindows() ? WorkspaceCopyPolicy.Package : WorkspaceCopyPolicy.Evaluation, skip: Skip);
            var feed = Directory.CreateDirectory(Path.Combine(stage, ".package-source"));
            foreach (var archive in archives)
            {
                File.Copy(archive, Path.Combine(feed.FullName, Path.GetFileName(archive)));
            }
            using var profile = new EnvironmentScope();
            profile.ApplyProfile(Path.Combine(stage, ".cli"));
            using var packageSdks = PackageSdks.Prepare(stage);
            inspection.ReadPackages(stage);
            inspection.Evaluate(stage, sdk, projects, configuration);
            inspection.ClassifySharedSources();
        }
        finally
        {
            temporary.Delete(recursive: true);
        }

        var json = JsonSerializer.Serialize(inspection, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        // Replace the directory entry so an existing hard link cannot modify another workspace file.
        var pending = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetRandomFileName());
        try
        {
            File.WriteAllText(pending, json + "\n");
            File.Move(pending, destination, overwrite: true);
        }
        finally
        {
            File.Delete(pending);
        }
    }

    private void ClassifySharedSources()
    {
        var shared = Directories.Values.SelectMany(entries => entries)
            .SelectMany(entry => entry.OwnedSources.Concat(entry.SharedSources))
            .CountBy(file => file, StringComparer.Ordinal)
            .Where(pair => pair.Value > 1)
            .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var entries in Directories.Values)
        {
            for (var index = 0; index < entries.Count; index++)
            {
                var entry = entries[index];
                var common = entry.OwnedSources.Where(shared.Contains).ToArray();
                if (common.Length != 0)
                {
                    entries[index] = entry with
                    {
                        OwnedSources = entry.OwnedSources.Except(common).ToArray(),
                        SharedSources = entry.SharedSources.Concat(common).Order(StringComparer.Ordinal).ToArray()
                    };
                }
            }
        }
    }

    private void ReadPackages(string root)
    {
        const string name = "nuget.lock.json";
        var path = Path.Combine(root, name);
        if (!File.Exists(path))
        {
            return;
        }
        packages = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(path));
            foreach (var package in json.RootElement.GetProperty("packages").EnumerateArray())
            {
                var id = package.GetProperty("id").GetString() ?? "";
                var version = package.GetProperty("version").GetString() ?? "";
                if (!RelativePathComponents.IsSimpleAsciiName(id) || !RelativePathComponents.IsSimpleAsciiName(version) ||
                    !packages.Add(id + "/" + version))
                {
                    throw new InvalidDataException("Invalid or duplicate NuGet identity: " + id + "/" + version);
                }
            }
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or InvalidDataException)
        {
            packages.Clear();
            Diagnostics.Add(new(name, "invalid-lock", error.Message));
        }
    }

    private void Evaluate(string root, string sdk, List<string> projects, string configuration)
    {
        using var collection = new ProjectCollection();
        var options = new ProjectOptions
        {
            ProjectCollection = collection,
            EvaluationContext = EvaluationContext.Create(EvaluationContext.SharingPolicy.Shared),
            LoadSettings = ProjectLoadSettings.DoNotEvaluateElementsWithFalseCondition,
            GlobalProperties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Configuration"] = configuration,
                ["IsGraphBuild"] = "true",
                ["ImportProjectExtensionProps"] = "false",
                ["ImportProjectExtensionTargets"] = "false",
                ["NETCoreSdkBundledVersionsProps"] = MSBuildPolicy.BundledVersionsProps(sdk)
            }
        };
        foreach (var path in projects.Order(StringComparer.Ordinal))
        {
            try
            {
                var project = Project.FromFile(Path.Combine(root, path), options);
                var outer = Inspect(root, path, project);
                var entry = outer.TargetFrameworks.Length == 0 || outer.IsTraversal
                    ? outer : InspectFrameworks(root, outer, options);
                var directory = RelativePathComponents.LogicalParent(path) ?? "";
                if (!Directories.TryGetValue(directory, out var entries))
                {
                    Directories.Add(directory, entries = []);
                }
                entries.Add(entry);
            }
            catch (Exception error) when (error is InvalidProjectFileException or InvalidDataException or IOException or InvalidOperationException or ArgumentException)
            {
                var code = (error as InvalidProjectFileException)?.ErrorCode;
                Diagnostics.Add(new(path, string.IsNullOrEmpty(code) ? "evaluation" : code, error.Message.Replace(root, ".")));
            }
        }
    }

    private Entry InspectFrameworks(string root, Entry outer, ProjectOptions options)
    {
        var frameworks = outer.TargetFrameworks.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (outer.TargetFramework.Length != 0 || frameworks.Length == 0 ||
            frameworks.Distinct(StringComparer.OrdinalIgnoreCase).Count() != frameworks.Length)
        {
            throw new InvalidDataException("Expected distinct TargetFrameworks without a simultaneous TargetFramework");
        }
        var builds = new List<Entry>();
        var outputs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var framework in frameworks)
        {
            var project = Project.FromFile(Path.Combine(root, outer.Path), new ProjectOptions
            {
                ProjectCollection = options.ProjectCollection,
                EvaluationContext = options.EvaluationContext,
                LoadSettings = options.LoadSettings,
                GlobalProperties = new Dictionary<string, string>(options.GlobalProperties, StringComparer.OrdinalIgnoreCase)
                {
                    ["TargetFramework"] = framework
                }
            });
            var inner = Inspect(root, outer.Path, project);
            if (inner.TargetFramework != framework || inner.OutputPath is null)
            {
                throw new InvalidDataException($"Missing evaluated output for {framework}");
            }
            if (builds.Count > 0 && (inner.AssemblyName != builds[0].AssemblyName || inner.OutputType != builds[0].OutputType ||
                inner.TestProtocol != builds[0].TestProtocol || inner.TestCoverage != builds[0].TestCoverage ||
                inner.TestCoverageCollector != builds[0].TestCoverageCollector || !inner.TestAdapters.SequenceEqual(builds[0].TestAdapters)))
            {
                throw new InvalidDataException($"Assembly name, output type and test settings must agree across TargetFrameworks ({framework})");
            }
            outputs.Add(framework, inner.OutputPath);
            builds.Add(inner);
        }

        // The outer build can import different files and declare additional edges.
        builds.Add(outer);
        string[] Union(Func<Entry, string[]> select) => builds.SelectMany(select).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return builds[0] with
        {
            TargetFramework = "",
            TargetFrameworks = string.Join(';', frameworks),
            OutputPath = null,
            OutputPaths = outputs,
            OwnedSources = Union(build => build.OwnedSources),
            SharedSources = Union(build => build.SharedSources),
            ProjectReferences = Union(build => build.ProjectReferences),
            HasPackages = builds.Any(build => build.HasPackages),
            PublishAot = builds.Any(build => build.PublishAot),
            RequiresWholeGraph = builds.Any(build => build.RequiresWholeGraph),
            RequiresFullSync = true
        };
    }

    private Entry Inspect(string root, string path, Project project)
    {
        var instance = project.CreateProjectInstance();
        var traversal = GraphProjectKind.IsTraversal(instance);
        var publishAot = project.GetPropertyValue("PublishAot").Equals("true", StringComparison.OrdinalIgnoreCase);
        var output = project.GetPropertyValue("TargetPath");
        var outputType = project.GetPropertyValue("OutputType");
        var protocol = traversal ? null : WorkspaceInit.TestProtocol(instance, path);
        if (protocol is null && !traversal && outputType is "Exe" or "WinExe" && WorkspaceInit.IsTestName(path))
        {
            protocol = "executable";
        }
        var inputs = InspectSources(root, path, project, traversal);
        var tests = InspectTestPackages(project, path, protocol);
        return new(path)
        {
            Sdk = project.Xml.Sdk,
            TargetFramework = project.GetPropertyValue("TargetFramework"),
            TargetFrameworks = project.GetPropertyValue("TargetFrameworks"),
            OutputType = outputType,
            AssemblyName = project.GetPropertyValue("AssemblyName"),
            OutputPath = output.Length == 0 || traversal ? null :
                WorkspaceView.Safe(RelativePathComponents.LogicalRelative(root, Path.GetDirectoryName(output)!)),
            PublishAot = publishAot,
            IsTraversal = traversal,
            ProjectReferences = ProjectReferences(root, path, project),
            OwnedSources = inputs.Owned,
            SharedSources = inputs.Shared,
            HasPackages = traversal || project.GetItems("PackageReference").Count != 0,
            TestProtocol = protocol,
            TestAdapters = tests.Adapters,
            TestCoverage = tests.Coverage,
            TestCoverageCollector = tests.Collector,
            RequiresFullSync = publishAot || inputs.HasImports || !GraphEvaluation.SupportsCompileMembership(project, path),
            RequiresWholeGraph = publishAot || inputs.RequiresWholeGraph
        };
    }

    private sealed record Sources(string[] Owned, string[] Shared, bool HasImports, bool RequiresWholeGraph);

    private Sources InspectSources(string root, string path, Project project, bool traversal)
    {
        string Relative(string fullPath) => RelativePathComponents.LogicalRelative(root, fullPath);
        var directory = RelativePathComponents.LogicalParent(path);
        var prefix = directory is null ? "" : directory + "/";
        var sources = new SortedSet<string>(StringComparer.Ordinal) { path };
        static bool Allowed(string relative) =>
            !NuGetConfigs.IsConfig(relative) && RelativePathComponents.IsSafeRelative(relative) &&
            !relative.Split('/').Any(part => MSBuildPolicy.IsIgnoredWorkspaceEntry(part, isDirectory: true)) &&
            Path.GetFileName(relative) is not ("BUILD" or "BUILD.bazel" or "MODULE.bazel" or "MODULE.bazel.lock" or
                "nuget.lock.json" or "graph.generated.json" or "graph.generated.bzl");

        void AddSource(string fullPath)
        {
            var relative = Relative(fullPath);
            if (Allowed(relative) && File.Exists(fullPath))
            {
                sources.Add(relative);
            }
        }

        // Project files belong to their own groups and cannot be shared marker inputs.
        bool AllowedProbe(string source) => Allowed(source) && (source == path || !IsManagedProject(source));

        // Conditions may read files that never appear as MSBuild items. Only inspect
        // authored documents, excluding imports supplied by the SDK or package feed.
        var hasImports = false;
        var requiresWholeGraph = false;
        foreach (var document in project.Imports.Select(import => import.ImportedProject).Append(project.Xml))
        {
            var source = Relative(document.FullPath);
            if (!Allowed(source))
            {
                continue;
            }
            hasImports |= document != project.Xml;
            sources.Add(source);
            // Traversal selects project entries. It is never staged as a group,
            // so its conditions may probe the selected project files directly.
            if (traversal)
            {
                continue;
            }
            try
            {
                var probes = DocumentProbes.Read(project, document, Relative);
                requiresWholeGraph |= probes.RequiresWholeGraph;
                foreach (var file in probes.Files)
                {
                    if (!AllowedProbe(file))
                    {
                        throw new InvalidDataException($"Cannot declare the probe input {source} -> {file}");
                    }
                    sources.Add(file);
                }
            }
            catch (InvalidDataException error)
            {
                Diagnostics.Add(new(path, "unsupported-probe", error.Message));
            }
        }
        foreach (var item in MSBuildPolicy.TrackedFileItemKinds.SelectMany(project.GetItems))
        {
            AddSource(item.GetMetadataValue("FullPath"));
        }
        AddSource(Path.Combine(root, "global.json"));
        AddSource(Path.Combine(project.DirectoryPath, "packages.lock.json"));
        if (project.GetPropertyValue("AssemblyOriginatorKeyFile") is { Length: > 0 } key)
        {
            AddSource(Path.GetFullPath(key.Replace('\\', '/'), project.DirectoryPath));
        }

        bool Owned(string file) => file != "global.json" && file.StartsWith(prefix, StringComparison.Ordinal);
        return new(sources.Where(Owned).ToArray(), sources.Where(file => !Owned(file)).ToArray(), hasImports, requiresWholeGraph);
    }

    private string[] ProjectReferences(string root, string path, Project project)
    {
        var references = project.GetItems("ProjectReference")
            .Select(item => WorkspaceView.Safe(RelativePathComponents.LogicalRelative(root, item.GetMetadataValue("FullPath"))))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        foreach (var reference in references)
        {
            if (!File.Exists(Path.Combine(root, reference)))
            {
                Diagnostics.Add(new(path, "missing-reference", reference));
            }
        }
        return references;
    }

    private sealed record TestPackages(string[] Adapters, string? Coverage, string? Collector);

    private TestPackages InspectTestPackages(Project project, string path, string? protocol)
    {
        var testAdapters = new SortedSet<string>(StringComparer.Ordinal);
        if (protocol == "vstest" && packages is not null)
        {
            var runner = WorkspaceInit.RunnerId.ToLowerInvariant() + "/" + WorkspaceInit.RunnerVersion;
            if (!packages.Contains(runner))
            {
                Diagnostics.Add(new(path, "unlocked-runner", $"Expected {runner} in nuget.lock.json"));
            }
        }
        string? collector = null;
        string? coverage = null;
        foreach (var package in project.GetItems("PackageReference"))
        {
            var id = package.EvaluatedInclude.ToLowerInvariant();
            if (protocol == "mtp" && id == "coverlet.mtp")
            {
                coverage = "coverlet";
            }
            if (protocol != "vstest" || id is not ("xunit.runner.visualstudio" or "nunit3testadapter" or "mstest.testadapter" or "coverlet.collector"))
            {
                continue;
            }
            // Gazelle can bind an external package lock for adapters and the
            // pinned runner. Coverage collectors must be inspected locally.
            if (packages is null && id != "coverlet.collector")
            {
                continue;
            }
            var version = GraphEvaluation.PackageVersion(project, package).ToLowerInvariant();
            if (packages?.Contains(id + "/" + version) != true)
            {
                Diagnostics.Add(new(path, "unlocked-adapter", $"Expected {id}/{version} in nuget.lock.json"));
                continue;
            }
            var label = "@nuget//:" + id + "__" + version;
            if (id == "coverlet.collector")
            {
                coverage = "coverlet";
                collector = label;
            }
            else
            {
                testAdapters.Add(label);
            }
        }
        return new(testAdapters.ToArray(), coverage, collector);
    }
}
