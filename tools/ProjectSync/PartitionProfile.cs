namespace RulesMSBuild.ProjectSync;

// Only explicit mapping data can influence generation. Timings, if used,
// must first be converted to fixed, reviewable integer weights.
internal sealed class PartitionProfile
{
    internal const int DefaultSetup = 420;
    internal const int DefaultExternal = 9;

    public required int Version
    {
        get; init;
    }
    public required string GraphId
    {
        get; init;
    }
    public int SetupCost { get; init; } = DefaultSetup;
    public int ExternalCost { get; init; } = DefaultExternal;
    public Dictionary<string, ProjectWeight> Projects { get; init; } = [];

    internal void Validate(PartitionGraph? graph)
    {
        if (Version != 1 || graph is null || GraphId != graph.Identity)
        {
            throw new InvalidDataException("Expected a version 1 partition profile for this graphId");
        }
        if (SetupCost is < 1 or > 1_000_000 || ExternalCost is < 0 or > 1_000_000 || Projects is null)
        {
            throw new InvalidDataException("Invalid partition profile costs or projects");
        }
        foreach (var (path, weight) in Projects)
        {
            if (!graph.Projects.ContainsKey(path) || weight is null ||
                weight.CompileCost is < 1 or > 1_000_000 || weight.BodyEdits is < 0 or > 1_000_000 ||
                weight.ApiEdits is < 0 or > 1_000_000)
            {
                throw new InvalidDataException("Invalid partition profile project or weight: " + path);
            }
        }
    }
}

internal sealed class ProjectWeight
{
    public int? CompileCost
    {
        get; init;
    }
    public int BodyEdits { get; init; } = 9;
    public int ApiEdits { get; init; } = 1;
}

internal sealed class PartitionCosts(PartitionProfile? profile)
{
    internal int Setup => profile?.SetupCost ?? PartitionProfile.DefaultSetup;
    internal int External => profile?.ExternalCost ?? PartitionProfile.DefaultExternal;

    internal long Compile(PartitionProject project) =>
        profile?.Projects.GetValueOrDefault(project.Path)?.CompileCost ?? project.CompileCost;

    internal (int Body, int Api) Edits(string path)
    {
        var weight = profile?.Projects.GetValueOrDefault(path);
        return weight is null ? (9, 1) : (weight.BodyEdits, weight.ApiEdits);
    }

    // Isolating a frequently edited private library may avoid recompiling
    // its entire branch. Only consider a bounded set with above-average
    // edit frequency, then let the normal cost and legality checks decide.
    internal string[] HotProjects(PartitionGraph graph, Dictionary<string, string> pins)
    {
        if (profile is null)
        {
            return [];
        }
        long Frequency(string path) => Edits(path).Body + Edits(path).Api;
        long total = graph.Projects.Keys.Sum(Frequency);
        return graph.Projects.Values
            .Where(p => p.Consumers == 1 && p.Library && !p.NeedsImplementation && !pins.ContainsKey(p.Path) &&
                Frequency(p.Path) * graph.Projects.Count > 2 * total)
            .OrderByDescending(p => Frequency(p.Path))
            .ThenBy(p => p.Path, StringComparer.Ordinal)
            .Take(8).Select(p => p.Path).ToArray();
    }
}
