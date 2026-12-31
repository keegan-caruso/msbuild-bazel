using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Build.Graph;

namespace RulesMSBuild.ProjectSync;

// Weights are relative units, never measured milliseconds. Keep source bytes
// diagnostic-only so editing a method cannot move a partition boundary.
internal sealed record PartitionProject(string Path, string[] References, bool Library,
    bool NeedsImplementation, int SourceCount, long SourceBytes, int Dependencies)
{
    public int Consumers
    {
        get; internal set;
    }
    public int Depth
    {
        get; internal set;
    }
    public int CompileCost => 100 + 2 * Math.Min(SourceCount, 4096);
}

internal sealed class PartitionGraph
{
    // Keep one owner per project path. MSBuild's outer build still dispatches
    // all configured inner builds inside that owner.
    internal sealed record Projection(
        SortedDictionary<string, List<ProjectGraphNode>> Owners,
        SortedDictionary<string, string[]> References,
        Dictionary<string, string[]> TargetRoots);

    internal static Projection? Project(EvaluatedGraph evaluated, AnalyzedGraph qualified)
    {
        var graph = evaluated.Graph;
        string PathOf(ProjectGraphNode node) => evaluated.Relative(node.ProjectInstance.FullPath);
        static bool IsDispatchProperty(string key) => key is "IsGraphBuild" or "TargetFramework";
        var owners = new SortedDictionary<string, List<ProjectGraphNode>>(StringComparer.Ordinal);
        var references = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var frontier = new Dictionary<ProjectGraphNode, string[]>();
        foreach (var node in graph.ProjectNodesTopologicallySorted)
        {
            var project = node.ProjectInstance;
            var path = PathOf(node);
            // Re-rooting a project must reproduce its global properties.
            // Keep the original coordinator whenever an edge adds, removes or changes
            // properties, including TraversalGlobalProperties overrides.
            var globals = project.GlobalProperties;
            if (globals.Any(pair => !IsDispatchProperty(pair.Key) && evaluated.EvaluationProperties.GetValueOrDefault(pair.Key) != pair.Value) ||
                evaluated.EvaluationProperties.Keys.Any(key => !IsDispatchProperty(key) && !globals.ContainsKey(key)) ||
                GraphProjectKind.IsTraversal(project) && (project.GetPropertyValue("TraversalGlobalProperties").Length != 0 ||
                    project.GetItems("ProjectReference").Any(item => !string.IsNullOrWhiteSpace(item.GetMetadataValue("AdditionalProperties").Trim(';')))))
            {
                return null;
            }
            var children = node.ProjectReferences.SelectMany(child => frontier[child]).Distinct(StringComparer.Ordinal).ToArray();
            if (GraphProjectKind.IsTraversal(project) || project.GetPropertyValue("IsCrossTargetingBuild") == "true")
            {
                frontier[node] = children;
                continue;
            }
            if (!path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || !GraphProjectKind.HasAssembly(project) ||
                project.GetPropertyValue("TargetFramework").Length == 0 || !qualified.CanUseReferenceBoundary(node) ||
                qualified.ImplementationDependencies[node].Length != 0)
            {
                return null;
            }
            frontier[node] = [path];
            if (!owners.TryGetValue(path, out var configurations))
            {
                owners.Add(path, configurations = []);
                references.Add(path, new(StringComparer.Ordinal));
            }
            configurations.Add(node);
            references[path].UnionWith(children);
        }
        // ExternalProject is keyed by path. Only an owner with a single
        // configuration can serve as an external producer.
        if (owners.Count < 2 || references.Values.SelectMany(paths => paths).Any(path =>
            qualified.Declarations[path].Configurations is not { Length: 1 }))
        {
            return null;
        }
        // Unlike Build, Pack and Publish are not forwarded along every
        // ProjectReference. Keep the SDK's target-specific entry points.
        var roots = new Dictionary<string, string[]>();
        foreach (var target in new[] { "Build", "Pack", "Publish" })
        {
            var paths = PackagingOutputs.Requested(graph, target).Select(PathOf)
                .Where(owners.ContainsKey).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (paths.Length > 0)
            {
                roots.Add(target, paths);
            }
        }
        if (!roots.ContainsKey("Build"))
        {
            return null;
        }
        var edges = new SortedDictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (path, children) in references)
        {
            edges.Add(path, children.ToArray());
        }
        return new(owners, edges, roots);
    }

    internal SortedDictionary<string, PartitionProject> Projects { get; } = new(StringComparer.Ordinal);
    internal List<PartitionProject> BottomUp { get; } = [];
    internal string Identity
    {
        get;
    }

    internal PartitionGraph(IEnumerable<PartitionProject> projects)
    {
        foreach (var project in projects)
        {
            Projects.Add(project.Path, project);
        }
        var parents = Projects.Keys.ToDictionary(path => path, _ => new List<PartitionProject>(), StringComparer.Ordinal);
        var pending = new Dictionary<string, int>(StringComparer.Ordinal);
        var ready = new Queue<PartitionProject>();
        foreach (var project in Projects.Values)
        {
            pending[project.Path] = project.References.Length;
            if (project.References.Length == 0)
            {
                ready.Enqueue(project);
            }
            foreach (var reference in project.References)
            {
                parents[reference].Add(project);
            }
        }
        while (ready.TryDequeue(out var project))
        {
            BottomUp.Add(project);
            project.Consumers = parents[project.Path].Count;
            foreach (var parent in parents[project.Path])
            {
                parent.Depth = Math.Max(parent.Depth, project.Depth + 1);
                if (--pending[parent.Path] == 0)
                {
                    ready.Enqueue(parent);
                }
            }
        }
        if (BottomUp.Count != Projects.Count)
        {
            throw new InvalidDataException("Cycle in synchronized project references");
        }
        var shape = Projects.Values.Select(p => new { p.Path, p.References, p.Library, p.NeedsImplementation });
        Identity = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(shape))));
    }

    internal static void Report(PartitionGraph? graph, PartitionPlan? plan)
    {
        Console.WriteLine("PROJECT_SYNC_PARTITIONS " + JsonSerializer.Serialize(new
        {
            version = 1,
            eligible = graph is not null,
            graphId = graph?.Identity,
            plan,
            projects = graph?.Projects.Values
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }
}
