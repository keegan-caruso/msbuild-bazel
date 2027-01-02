namespace RulesMSBuild.ProjectSync;

internal sealed record SyncOptions(
    string Root,
    string Sdk,
    string[] Entries,
    bool Check,
    string OutputRoot,
    string Configuration = "Release",
    string Framework = "",
    WorkspaceView? View = null,
    bool PackageBuild = false,
    string[]? PackageInputs = null,
    GraphMappings? Mappings = null,
    bool ResolveReferences = false,
    string? PublicationRoot = null,
    bool SingleNode = false,
    bool PartitionReport = false,
    IReadOnlySet<string>? DeclaredSources = null,
    bool InferReferences = false,
    ProjectGroupPlan? GroupPlan = null,
    bool CompileMembership = false,
    bool ClassifyReferences = false,
    bool ContractOnly = false)
{
    internal ISourceInventory SourceInventory
    {
        get;
    } = DeclaredSources is { } sources
        ? new DeclaredSourceInventory(sources)
        : new WorkspaceSourceInventory(OutputRoot);

    internal GraphMappings ResolvedMappings => Mappings ?? new GraphMappings(null);
    internal bool CompilePlaceholders => InferReferences || CompileMembership;
    internal bool LockedGroupRestore => GroupPlan is not null && ResolveReferences &&
        View?.DefaultPackageLock is not null && PackageInputs is not { Length: > 0 } && !OperatingSystem.IsWindows();
}
