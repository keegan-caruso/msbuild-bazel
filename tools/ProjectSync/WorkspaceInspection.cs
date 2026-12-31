using System.Text.Json;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Globbing;

namespace RulesMSBuild.ProjectSync;

// One evaluation per project, independent of the number of directories visited by a generator.
// Keep the evaluated direct edges (including Traversal globs) before graph expansion.
internal sealed class WorkspaceInspection
{
    internal sealed record Diagnostic(string Path, string Code, string Message);

    internal sealed record Entry(string Path, string Sdk, string TargetFramework, string TargetFrameworks,
        string OutputType, string AssemblyName, string? OutputPath, bool PublishAot, bool IsTraversal,
        string[] ProjectReferences, string[] OwnedSources, string[] SharedSources, bool HasPackages,
        string? TestProtocol, string[] TestAdapters, string? TestCoverage, string? TestCoverageCollector,
        bool RequiresFullSync, bool RequiresWholeGraph);

    public SortedDictionary<string, List<Entry>> Directories { get; } = new(StringComparer.Ordinal);
    public List<Diagnostic> Diagnostics { get; } = [];

    private readonly HashSet<string> packages = new(StringComparer.OrdinalIgnoreCase);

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
                if (RelativePathComponents.NativeComparer.Equals(file, destination) || file == stage || name is ".package-source" or ".cli" or "node_modules" ||
                    name.StartsWith("bazel-", StringComparison.Ordinal) || patterns.Any(pattern => pattern.IsMatch(file)) ||
                    (attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
                if ((attributes & FileAttributes.Directory) == 0 && Path.GetExtension(name) is ".csproj" or ".fsproj" or ".vbproj" or ".proj")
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
                var entry = Inspect(root, path, project);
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

    private Entry Inspect(string root, string path, Project project)
    {
        string Relative(string fullPath) => RelativePathComponents.LogicalRelative(root, fullPath);
        var directory = RelativePathComponents.LogicalParent(path);
        var prefix = directory is null ? "" : directory + "/";
        var sources = new SortedSet<string>(StringComparer.Ordinal) { path };
        static bool Allowed(string relative) =>
            !relative.Equals("NuGet.Config", StringComparison.OrdinalIgnoreCase) && RelativePathComponents.IsSafeRelative(relative) &&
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
        bool AllowedProbe(string source) => Allowed(source) && (source == path || !source.EndsWith(".csproj", StringComparison.Ordinal));

        // Conditions may read files that never appear as MSBuild items. Only inspect
        // authored documents, excluding imports supplied by the SDK or package feed.
        var publishAot = project.GetPropertyValue("PublishAot").Equals("true", StringComparison.OrdinalIgnoreCase);
        var requiresFullSync = publishAot || !GraphEvaluation.SupportsCompileMembership(project, path);
        var requiresWholeGraph = publishAot;
        foreach (var document in project.Imports.Select(import => import.ImportedProject).Append(project.Xml))
        {
            var source = Relative(document.FullPath);
            if (!Allowed(source))
            {
                continue;
            }
            requiresFullSync |= document != project.Xml;
            sources.Add(source);
            try
            {
                requiresWholeGraph |= ProjectGroupPlan.CollectProbes(project, document, Relative, AllowedProbe, sources, inspection: true);
                requiresWholeGraph |= ProjectGroupPlan.HasWildcardReferences(project, document);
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
            AddSource(Path.GetFullPath(key, project.DirectoryPath));
        }
        var references = project.GetItems("ProjectReference")
            .Select(item => WorkspaceView.Safe(Relative(item.GetMetadataValue("FullPath"))))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        foreach (var reference in references)
        {
            if (!File.Exists(Path.Combine(root, reference)))
            {
                Diagnostics.Add(new(path, "missing-reference", reference));
            }
        }

        var instance = project.CreateProjectInstance();
        var traversal = GraphProjectKind.IsTraversal(instance);
        var protocol = traversal ? null : WorkspaceInit.TestProtocol(instance, path);
        if (protocol is null && !traversal && project.GetPropertyValue("OutputType") is "Exe" or "WinExe" && WorkspaceInit.IsTestName(path))
        {
            protocol = "executable";
        }
        var output = project.GetPropertyValue("TargetPath");
        var outputDirectory = output.Length == 0 || traversal ? null : WorkspaceView.Safe(Relative(Path.GetDirectoryName(output)!));
        var testAdapters = new SortedSet<string>(StringComparer.Ordinal);
        string? collector = null;
        string? coverage = null;
        var dependencies = project.GetItems("PackageReference");
        foreach (var package in dependencies)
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
            var version = GraphEvaluation.PackageVersion(project, package).ToLowerInvariant();
            if (!packages.Contains(id + "/" + version))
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

        bool Owned(string file) => file != "global.json" && file.StartsWith(prefix, StringComparison.Ordinal);
        return new(path, project.Xml.Sdk, project.GetPropertyValue("TargetFramework"), project.GetPropertyValue("TargetFrameworks"),
            project.GetPropertyValue("OutputType"), project.GetPropertyValue("AssemblyName"), outputDirectory,
            publishAot, traversal,
            references, sources.Where(Owned).ToArray(), sources.Where(file => !Owned(file)).ToArray(),
            traversal || dependencies.Count != 0, protocol, testAdapters.ToArray(), coverage, collector, requiresFullSync, requiresWholeGraph);
    }
}
