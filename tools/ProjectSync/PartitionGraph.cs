using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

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
