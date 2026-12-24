namespace RulesMSBuild.GraphBuild;

internal sealed record GraphContract(
    int Version,
    string Entry,
    string SdkVersion,
    Dictionary<string, string> Properties,
    string[] SharedInputs,
    Dictionary<string, ProjectContract> Projects,
    Dictionary<string, string>? DefinitionDigests = null, string[]? Entries = null, string[]? PackageDigests = null, Dictionary<string, string>? ToolProperties = null, RestoreContract? Restore = null, string[]? InputDirectories = null, string[]? TemporaryDirectories = null, Dictionary<string, Dictionary<string, string>>? EntryProperties = null, Dictionary<string, InputTreeContract>? InputTrees = null,
    Dictionary<string, ExternalProject>? ExternalProjects = null, bool StaticGraphRestoreEligible = false, Dictionary<string, string[]>? PartitionReferences = null, bool BatchRestoreEligible = false,
    Dictionary<string, CppCliHelperContract>? CppCliHelpers = null)
{
    internal bool OwnedOnly
    {
        get; init;
    }

    // Select before validating ownership, computing fingerprints or staging
    // outputs. A Build action must never promise the products of a later Pack.
    internal GraphContract ForTarget(string target)
    {
        if (target is not ("Pack" or "Publish"))
        {
            return this;
        }
        return this with
        {
            Projects = Projects.ToDictionary(pair => pair.Key, pair => pair.Value with
            {
                Configurations = pair.Value.Configurations?.Select(configuration => configuration.ForTarget(target)).ToArray()
            }, StringComparer.Ordinal)
        };
    }
}

internal sealed record InputTreeContract(string[] Files, string[] Directories);

internal sealed record RestoreContract(string[] Inputs, string[] Outputs, string[]? BuildInputs = null);

// Inputs include task reads that evaluation cannot discover. Outputs are owned
// directories or required files relative to the workspace; dependency copies are handled separately.
internal sealed record ProjectContract(string[] Inputs, string[] OutputDirectories,
    bool ReferenceBoundary = false, Dictionary<string, string>? DependencyCopies = null,
    ProjectConfiguration[]? Configurations = null, string[]? OutputFiles = null, string[]? ImplementationDependencies = null, string? CompilerReference = null, Dictionary<string, string>? CompilerReferences = null, bool CompilerReferencesComplete = false, string[]? CompileGlobs = null);

// Selectors match global properties, including an empty value for an absent
// property (for example the outer node of a multi-targeted project).
internal sealed record ProjectConfiguration(Dictionary<string, string> Properties,
    string[] Inputs, string[] OutputDirectories, bool ReferenceBoundary = false,
    Dictionary<string, string>? DependencyCopies = null, string[]? OutputFiles = null, string[]? ImplementationDependencies = null, string? CompilerReference = null, Dictionary<string, string>? CompilerReferences = null, bool CompilerReferencesComplete = false, string[]? CompileGlobs = null,
    string[]? PackOutputFiles = null, string? PublishDirectory = null)
{
    internal ProjectConfiguration ForTarget(string target) => target switch
    {
        "Pack" when PackOutputFiles is { Length: > 0 } => this with
        {
            OutputFiles = (OutputFiles ?? []).Concat(PackOutputFiles).Distinct(StringComparer.Ordinal).ToArray()
        },
        "Publish" when PublishDirectory is not null => this with
        {
            OutputDirectories = [.. OutputDirectories, PublishDirectory]
        },
        _ => this
    };
}
