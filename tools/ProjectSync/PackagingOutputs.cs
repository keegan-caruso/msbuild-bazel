using Microsoft.Build.Execution;
using Microsoft.Build.Graph;
using NuGet.Build.Tasks.Pack;

namespace RulesMSBuild.ProjectSync;

// Ask the SDK's path calculator for the archive names without executing project
// targets during sync. A shared package directory must never become one node's tree.
internal sealed class PackagingOutputs(ProjectGraph graph, Func<string, string> relative)
{
    private readonly HashSet<ProjectGraphNode> pack = Requested(graph, "Pack");
    private readonly HashSet<ProjectGraphNode> publish = Requested(graph, "Publish");

    internal static HashSet<ProjectGraphNode> Requested(ProjectGraph graph, string target) =>
        graph.GetTargetLists([target]).Where(pair => pair.Value.Contains(target, StringComparer.OrdinalIgnoreCase))
            .Select(pair => pair.Key).ToHashSet();

    internal static string OutputDirectory(ProjectInstance project, string property) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.GetPropertyValue(property).Replace('\\', '/'), Path.GetDirectoryName(project.FullPath)!));

    internal string? PublishDirectory(ProjectGraphNode node)
    {
        var project = node.ProjectInstance;
        if (!publish.Contains(node) || !GraphProjectKind.HasAssembly(project) ||
            project.GetPropertyValue("IsPublishable").Equals("false", StringComparison.OrdinalIgnoreCase) ||
            project.GetPropertyValue("PublishDir").Length == 0)
        {
            return null;
        }
        var path = relative(OutputDirectory(project, "PublishDir"));
        return new[] { "OutputPath", "IntermediateOutputPath" }.Select(property => relative(OutputDirectory(project, property)))
            .Any(root => path == root || path.StartsWith(root + "/", StringComparison.Ordinal)) ? null : path;
    }

    internal string[] PackFiles(ProjectGraphNode node, string[] explicitFiles)
    {
        var project = node.ProjectInstance;
        bool Enabled(string name) => project.GetPropertyValue(name).Equals("true", StringComparison.OrdinalIgnoreCase);
        if (!pack.Contains(node) || !Enabled("IsPackable") || !project.Targets.ContainsKey("_GetOutputItemsFromPack") ||
            GraphProjectKind.IsTraversal(project) || GraphProjectKind.IsNoTargets(project) ||
            explicitFiles.Any(path => path.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase)))
        {
            return [];
        }
        if (project.GetPropertyValue("NuspecFile").Length != 0)
        {
            throw new InvalidDataException("Declare custom NuspecFile archives in outputFiles: " + relative(project.FullPath));
        }
        var task = new GetPackOutputItemsTask
        {
            PackageId = project.GetPropertyValue("PackageId"),
            PackageVersion = project.GetPropertyValue("PackageVersion"),
            PackageOutputPath = OutputDirectory(project, "PackageOutputPath"),
            NuspecOutputPath = OutputDirectory(project, "NuspecOutputPath"),
            IncludeSymbols = Enabled("IncludeSymbols"),
            IncludeSource = Enabled("IncludeSource"),
            SymbolPackageFormat = project.GetPropertyValue("SymbolPackageFormat")
        };
        if (!task.Execute())
        {
            throw new InvalidDataException("Could not resolve SDK package outputs: " + relative(project.FullPath));
        }
        var archives = task.OutputPackItems.Select(item => item.ItemSpec)
            .Where(path => Path.GetExtension(path) is ".nupkg" or ".snupkg").ToArray();
        var primary = archives.Where(path => Path.GetExtension(path) == ".nupkg").MinBy(path => path.Length)
            ?? throw new InvalidDataException("SDK did not declare a package archive: " + relative(project.FullPath));
        // SDK 10's calculator always returns versioned names, even when Pack
        // omits the version. Preserve NuGet's suffix for each symbol format.
        if (Enabled("OutputFileNamesWithoutVersion"))
        {
            var prefix = Path.ChangeExtension(primary, null);
            archives = archives.Select(path => Path.Combine(task.PackageOutputPath, task.PackageId + path[prefix.Length..])).ToArray();
        }
        return archives.Select(relative).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }
}
