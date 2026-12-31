using System.Security.Cryptography;
using System.Text;

namespace RulesMSBuild.ProjectSync;

internal sealed class PartitionOptions
{
    public int MaxProjectsPerPartition { get; init; } = 64;
    public int MaxPartitions { get; init; } = 64;
    public int Parallelism { get; init; } = 2;
    public PartitionProfile? Profile { get; init; } = null;
    public Dictionary<string, string[]> PinnedGroups { get; init; } = [];

    internal Dictionary<string, string> Validate(PartitionGraph? graph)
    {
        if (MaxProjectsPerPartition is < 1 or > 4096 || MaxPartitions is < 1 or > 128 ||
            Parallelism is < 1 or > 128 || PinnedGroups is null || PinnedGroups.Count > MaxPartitions)
        {
            throw new InvalidDataException("Invalid partitioning limits or pinnedGroups");
        }
        var pins = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, members) in PinnedGroups)
        {
            if (name.Length == 0 || name.StartsWith("auto_", StringComparison.Ordinal) ||
                name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) ||
                members is null || members.Length == 0 || members.Length > MaxProjectsPerPartition)
            {
                throw new InvalidDataException("Invalid pinned partition: " + name);
            }
            foreach (var member in members)
            {
                if (member is null || graph?.Projects.ContainsKey(member) != true || !pins.TryAdd(member, name))
                {
                    throw new InvalidDataException("Unknown or duplicate pinned project: " + member);
                }
            }
        }
        return pins;
    }
}

internal sealed record PartitionEstimate(long Clean, long Edit, long Work, long CriticalPath)
{
    public long Score => Clean + 4 * Edit;
}

internal sealed record PartitionPlan(string Reason, PartitionEstimate Whole, PartitionEstimate Estimate,
    SortedDictionary<string, string[]>? Groups, bool Profiled);

internal static class PartitionPlanner
{
    // Action setup includes Restore. External projects cost work even when
    // their implementation is shielded by a reference assembly.
    internal static PartitionPlan? Plan(PartitionGraph? graph, PartitionOptions options, bool coordinated = false)
    {
        var pins = options.Validate(graph);
        options.Profile?.Validate(graph);
        if (graph is null)
        {
            return null;
        }

        var costs = new PartitionCosts(options.Profile);
        var wholeCost = costs.Setup + graph.Projects.Values.Sum(costs.Compile);
        if (graph.Projects.Keys.All(p => costs.Edits(p) == (0, 0)))
        {
            throw new InvalidDataException("Expected nonzero partition profile edit weights");
        }
        var whole = new PartitionEstimate(wholeCost, wholeCost, wholeCost, wholeCost);
        var baseline = new PartitionPlan("whole", whole, whole, null, options.Profile is not null);
        if (pins.Count == 0 && (options.MaxPartitions == 1 || (!coordinated && graph.Projects.Count < 32 && options.Profile is null)))
        {
            return baseline;
        }

        // Consumers are visited before their dependencies. Only a sole
        // consumer can absorb a node. A shared dependency keeps one owner.
        var parents = new Dictionary<string, PartitionProject>(StringComparer.Ordinal);
        foreach (var parent in graph.Projects.Values)
        {
            foreach (var child in parent.References)
            {
                parents[child] = parent;
            }
        }
        PartitionPlan? best = pins.Count == 0 ? baseline : null;
        if (coordinated && pins.Count == 0 && options.Profile is null &&
            Assign(graph, options, pins, parents, 1, []) is { } leaves &&
            Estimate(graph, leaves, options.Parallelism, costs) is { } estimate)
        {
            return new("coordinated projects", whole, estimate, leaves, false);
        }
        var limits = new[] { options.MaxProjectsPerPartition, 32, 16, 8 }
            .Where(limit => limit <= options.MaxProjectsPerPartition).Distinct().ToArray();
        foreach (var limit in limits)
        {
            Consider(Assign(graph, options, pins, parents, limit, []), pins.Count > 0 ? "pinned" : "estimated savings");
        }

        // Price the regular candidates with the same profile as the new
        // ones. A hot-project cut must also fit the regular plan's clean budget.
        var regular = best;
        if (regular?.Groups is not null)
        {
            var isolated = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in costs.HotProjects(graph, pins))
            {
                // An API edit rebuilds the consumer too. Try keeping the pair
                // together and moving the rest of their group to one action.
                var parent = parents[path].Path;
                if (costs.Edits(path).Api > 0 && regular.Groups.Count < options.MaxPartitions)
                {
                    var (name, members) = regular.Groups.First(group => group.Value.Contains(path));
                    if (members.Length > 2 && members.Contains(parent))
                    {
                        Consider(new SortedDictionary<string, string[]>(regular.Groups, StringComparer.Ordinal)
                        {
                            [name] = [.. members.Where(p => p == path || p == parent)],
                            [name + "_deps"] = [.. members.Where(p => p != path && p != parent)]
                        }, "profile pair", regular.Estimate.Clean);
                    }
                }
                isolated.Add(path);
                foreach (var limit in limits)
                {
                    Consider(Assign(graph, options, pins, parents, limit, isolated), "profile isolation", regular.Estimate.Clean);
                }
            }
        }
        return best ?? throw new InvalidDataException("Pinned partitions require a legal acyclic library split within the configured limits");

        void Consider(SortedDictionary<string, string[]>? groups, string reason, long? cleanLimit = null)
        {
            if (groups is null || (groups.Count == 1 && pins.Count == 0))
            {
                return;
            }
            var estimate = Estimate(graph, groups, options.Parallelism, costs);
            if (estimate is null || (pins.Count == 0 && estimate.Clean * 100 > wholeCost * 105) ||
                estimate.Clean * 100 > cleanLimit * 105)
            {
                return;
            }
            if (best is null || estimate.Score < best.Estimate.Score ||
                (estimate.Score == best.Estimate.Score && groups.Count < best.Groups?.Count))
            {
                best = new(reason, whole, estimate, groups, options.Profile is not null);
            }
        }
    }

    private static SortedDictionary<string, string[]>? Assign(PartitionGraph graph, PartitionOptions options,
        Dictionary<string, string> pins, Dictionary<string, PartitionProject> parents, int limit, HashSet<string> isolated)
    {
        var owners = new Dictionary<string, string>(pins, StringComparer.Ordinal);
        var groups = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (name, members) in options.PinnedGroups)
        {
            groups.Add(name, [.. members]);
        }
        for (int i = graph.BottomUp.Count - 1; i >= 0; --i)
        {
            var node = graph.BottomUp[i];
            if (pins.ContainsKey(node.Path))
            {
                continue;
            }
            if (node.Consumers == 1 && !isolated.Contains(node.Path))
            {
                var parent = parents[node.Path];
                var owner = owners[parent.Path];
                // Preserve independent branches below a fan-out root.
                bool branch = parent.Consumers == 0 && parent.References.Length > 1 && node.References.Length != 0;
                if (!branch && !pins.ContainsKey(parent.Path) && groups[owner].Count < limit)
                {
                    owners.Add(node.Path, owner);
                    groups[owner].Add(node.Path);
                    continue;
                }
            }
            if (groups.Count >= options.MaxPartitions)
            {
                return null;
            }
            // This name is repeated in every staged MSBuild path. Keep the
            // common case short and extend colliding names in traversal order.
            var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(node.Path)));
            int length = 4;
            while (length < digest.Length && groups.ContainsKey("auto_" + digest[..length]))
            {
                length += 2;
            }
            var key = "auto_" + digest[..length];
            owners.Add(node.Path, key);
            groups.Add(key, [node.Path]);
        }

        var result = new SortedDictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (key, list) in groups)
        {
            result.Add(key, list.Order(StringComparer.Ordinal).ToArray());
        }
        return result;
    }

    private static PartitionEstimate? Estimate(PartitionGraph graph, SortedDictionary<string, string[]> groups,
        int parallelism, PartitionCosts weights)
    {
        var owner = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, members) in groups)
        {
            foreach (var member in members)
            {
                owner.Add(member, name);
            }
        }
        var costs = new Dictionary<string, long>(StringComparer.Ordinal);
        var dependencies = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var consumers = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (name, members) in groups)
        {
            // Just like project selection, follow actual paths, including
            // transitive external inputs. A diamond pays for a product once.
            var producers = new HashSet<string>(StringComparer.Ordinal);
            var seen = new HashSet<string>(members, StringComparer.Ordinal);
            var pending = new Stack<string>(members);
            while (pending.TryPop(out var path))
            {
                foreach (var child in graph.Projects[path].References)
                {
                    if (seen.Add(child))
                    {
                        if (!graph.Projects[child].Library)
                        {
                            return null;
                        }
                        producers.Add(owner[child]);
                        pending.Push(child);
                    }
                }
            }
            dependencies.Add(name, producers);
            seen.ExceptWith(members);
            long cost = weights.Setup + members.Sum(p => weights.Compile(graph.Projects[p])) + weights.External * (long)seen.Count;
            costs.Add(name, cost);
            foreach (var path in seen)
            {
                consumers[path] = consumers.GetValueOrDefault(path) + cost;
            }
        }

        // Grouping nonadjacent pins can introduce a cycle into a project DAG.
        // Keep this pass bounded by MaxPartitions, independent of graph size.
        var finish = new Dictionary<string, long>(StringComparer.Ordinal);
        while (finish.Count < groups.Count)
        {
            int before = finish.Count;
            foreach (var (name, producers) in dependencies)
            {
                if (finish.ContainsKey(name) || !producers.All(finish.ContainsKey))
                {
                    continue;
                }
                finish[name] = costs[name] + (producers.Count == 0 ? 0L : producers.Max(p => finish[p]));
            }
            if (finish.Count == before)
            {
                return null;
            }
        }

        // Use decimal for the weighted sum. Multiplying aggregate costs by
        // user-supplied edit frequencies can exceed Int64 on large graphs.
        decimal edits = 0;
        long frequency = 0;
        foreach (var project in graph.Projects.Values)
        {
            var (body, api) = weights.Edits(project.Path);
            frequency += body + api;
            edits += (body + api) * (decimal)costs[owner[project.Path]] +
                (project.NeedsImplementation ? body + api : api) * (decimal)consumers.GetValueOrDefault(project.Path);
        }
        long work = costs.Values.Sum();
        long critical = finish.Values.Max();
        return new(Math.Max(critical, (work + parallelism - 1) / parallelism),
            (long)(edits / frequency), work, critical);
    }
}
