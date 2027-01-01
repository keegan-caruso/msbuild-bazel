using System.Text.Json;
using System.Text.Json.Serialization;

namespace RulesMSBuild;

[JsonConverter(typeof(JsonStringEnumConverter<RestoreAssets>))]
internal enum RestoreAssets
{
    ProjectOnly,
    ManagedLibraries,
    PackageStore,
}

[JsonConverter(typeof(JsonStringEnumConverter<GraphEngine>))]
internal enum GraphEngine
{
    InProcess,
    DesktopGraphHost,
}

internal sealed record GraphContract(
    [property: JsonPropertyOrder(1)] int Version,
    [property: JsonPropertyOrder(2)] string Entry,
    [property: JsonPropertyOrder(4)] string SdkVersion,
    [property: JsonPropertyOrder(5)] Dictionary<string, string> Properties,
    [property: JsonPropertyOrder(7)] string[] SharedInputs,
    [property: JsonPropertyOrder(10)] Dictionary<string, ProjectContract> Projects,
    [property: JsonPropertyOrder(9), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? DefinitionDigests = null,
    [property: JsonPropertyOrder(3), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Entries = null,
    [property: JsonPropertyOrder(8), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? PackageDigests = null,
    [property: JsonPropertyOrder(6), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? ToolProperties = null,
    [property: JsonPropertyOrder(11), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RestoreContract? Restore = null,
    [property: JsonPropertyOrder(13), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? InputDirectories = null,
    [property: JsonPropertyOrder(14), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? TemporaryDirectories = null,
    [property: JsonPropertyOrder(15), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, Dictionary<string, string>>? EntryProperties = null,
    [property: JsonPropertyOrder(16), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, InputTreeContract>? InputTrees = null,
    [property: JsonPropertyOrder(20), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, ExternalProject>? ExternalProjects = null,
    [property: JsonPropertyOrder(17), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool StaticGraphRestoreEligible = false,
    [property: JsonPropertyOrder(19), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string[]>? PartitionReferences = null,
    [property: JsonPropertyOrder(18), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool BatchRestoreEligible = false,
    [property: JsonPropertyOrder(12), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, CppCliHelperContract>? CppCliHelpers = null,
    [property: JsonPropertyOrder(0), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? GeneratedBy = null,
    [property: JsonPropertyOrder(21), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? GroupRestoreEligible = null,
    [property: JsonPropertyOrder(22), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool GroupReferenceOnly = false,
    // Same project|framework keys and [directory, assembly, output type] tuples as the generated macro.
    [property: JsonPropertyOrder(23), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string[]>? ProjectOutputs = null,
    [property: JsonPropertyOrder(24), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string[]>? PublishOutputs = null) : IJsonOnDeserialized
{
    public const int MaxVersion = 13;

    // Authored properties are known at Sync, before an offline Restore action
    // can evaluate the project with its reduced SDK.
    [JsonPropertyOrder(25), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NativeAot
    {
        get; init;
    }

    // Sync selects package projection once, before Bazel partitions the graph.
    [JsonPropertyOrder(26), JsonRequired]
    public RestoreAssets RestorePlan
    {
        get; init;
    }

    // Include every possible partition root, not just the original entries.
    [JsonPropertyOrder(27), JsonRequired]
    public string[] RestoreLockedMode { get; init; } = [];

    [JsonPropertyOrder(28), JsonRequired]
    public GraphEngine ExecutionEngine
    {
        get; init;
    }

    void IJsonOnDeserialized.OnDeserialized()
    {
        if (!Enum.IsDefined(RestorePlan) || !Enum.IsDefined(ExecutionEngine) || RestoreLockedMode is null ||
            RestoreLockedMode.Any(string.IsNullOrWhiteSpace))
        {
            throw new JsonException("Invalid RestorePlan, RestoreLockedMode or ExecutionEngine. Rerun sync.");
        }
    }

    [JsonIgnore]
    internal bool OwnedOnly
    {
        get; init;
    }

    internal void RequireVersion(int minVersion, string feature)
    {
        if (Version < minVersion || Version > MaxVersion)
        {
            throw new InvalidDataException(minVersion == MaxVersion
                ? $"{feature} require graph contract version {MaxVersion}"
                : $"{feature} require graph contract version {minVersion}..{MaxVersion}");
        }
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

internal sealed record RestoreContract(
    string[] Inputs,
    string[] Outputs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? BuildInputs = null,
    [property: JsonIgnore] bool Inferred = false);

internal sealed record CppCliHelperContract(
    string Project,
    string Sha256,
    string TargetFramework,
    string RuntimeIdentifier,
    string? AssetsDirectory = null,
    string[]? ReferenceCaches = null)
{
    internal string Lock => CppCliOutputPaths.StagedLockPath(Project);
    internal string Directory => CppCliOutputPaths.HelperDirectory(Project);
    internal string RestoreDirectory => AssetsDirectory ?? Directory + "/obj";
    internal static string StableLock(string native) => CppCliOutputPaths.StableLockPath(native);

    internal string[] RequiredOutputs => CppCliOutputPaths.Outputs(Project, RestoreDirectory);
    internal string[] Outputs => [.. RequiredOutputs, .. ReferenceCaches ?? []];
}

internal sealed record ExternalProject(
    string Framework,
    string Implementation,
    string Reference,
    string Symbols,
    bool ResolveDependencies = false,
    bool ReferenceOnly = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Packaging = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExternalProject[]? AdditionalFrameworks = null)
{
    internal IEnumerable<ExternalProject> Configurations() => [this, .. AdditionalFrameworks ?? []];

    internal string InputPath => ".graph-refs/" + Implementation;
    internal string ReferenceInput => (ResolveDependencies || Packaging) && !ReferenceOnly && Reference.Length > 0 ? ".graph-refs/" + Reference : InputPath;
    internal string DependenciesPath => InputPath + ".references.json";
    internal string IndexPath => InputPath + ".copies.json";

    internal IEnumerable<string> Inputs()
    {
        yield return InputPath;
        if (ReferenceOnly)
        {
            yield return DependenciesPath;
        }
        else if (ResolveDependencies || Packaging)
        {
            if (ResolveDependencies)
            {
                yield return IndexPath;
            }
            if (Packaging && Symbols.Length > 0)
            {
                yield return ".graph-refs/" + Symbols;
            }
            if (Reference.Length > 0)
            {
                yield return ReferenceInput;
            }
        }
    }
}

// Inputs include task reads that evaluation cannot discover. Outputs are owned
// directories or required files relative to the workspace; dependency copies are handled separately.
internal sealed record ProjectContract(
    [property: JsonPropertyOrder(0)] string[] Inputs,
    [property: JsonPropertyOrder(1)] string[] OutputDirectories,
    [property: JsonPropertyOrder(3), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ReferenceBoundary = false,
    [property: JsonPropertyOrder(4), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? DependencyCopies = null,
    [property: JsonPropertyOrder(2), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProjectConfiguration[]? Configurations = null,
    [property: JsonPropertyOrder(5), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? OutputFiles = null,
    [property: JsonPropertyOrder(6), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? ImplementationDependencies = null,
    [property: JsonPropertyOrder(7), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CompilerReference = null,
    [property: JsonPropertyOrder(8), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? CompilerReferences = null,
    [property: JsonPropertyOrder(9), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool CompilerReferencesComplete = false,
    [property: JsonPropertyOrder(10), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? CompileGlobs = null)
{
    // The two wire formats use different property orders and default handling.
    // Keep the configured-to-flat projection here so every runner selects the same fields.
    internal ProjectContract SelectConfiguration(ProjectConfiguration selected) => new(
        Inputs.Concat(selected.Inputs).Distinct(StringComparer.Ordinal).ToArray(),
        selected.OutputDirectories, selected.ReferenceBoundary, selected.DependencyCopies,
        OutputFiles: selected.OutputFiles, ImplementationDependencies: selected.ImplementationDependencies,
        CompilerReference: selected.CompilerReference, CompilerReferences: selected.CompilerReferences,
        CompilerReferencesComplete: selected.CompilerReferencesComplete,
        CompileGlobs: (CompileGlobs ?? []).Concat(selected.CompileGlobs ?? []).ToArray());

    internal IEnumerable<string> AllInputs() =>
        Inputs.Concat((Configurations ?? []).SelectMany(configuration => configuration.Inputs));

    internal IEnumerable<string> AllOutputDirectories() =>
        OutputDirectories.Concat((Configurations ?? []).SelectMany(configuration => configuration.OutputDirectories));

    internal IEnumerable<string> AllOutputFiles() =>
        (OutputFiles ?? []).Concat((Configurations ?? []).SelectMany(configuration => configuration.OutputFiles ?? []));

    internal IEnumerable<string> AllCompileGlobs() =>
        (CompileGlobs ?? []).Concat((Configurations ?? []).SelectMany(configuration => configuration.CompileGlobs ?? []));

    internal IEnumerable<KeyValuePair<string, string>> AllDependencyCopies() =>
        (DependencyCopies ?? []).Concat((Configurations ?? []).SelectMany(configuration => configuration.DependencyCopies ?? []));
}

// Selectors match global properties, including an empty value for an absent
// property (for example the outer node of a multi-targeted project).
internal sealed record ProjectConfiguration(
    [property: JsonPropertyOrder(0)] Dictionary<string, string> Properties,
    [property: JsonPropertyOrder(1)] string[] Inputs,
    [property: JsonPropertyOrder(12)] string[] OutputDirectories,
    [property: JsonPropertyOrder(6)] bool ReferenceBoundary = false,
    [property: JsonPropertyOrder(11), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? DependencyCopies = null,
    [property: JsonPropertyOrder(3), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? OutputFiles = null,
    [property: JsonPropertyOrder(7), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? ImplementationDependencies = null,
    [property: JsonPropertyOrder(8)] string? CompilerReference = null,
    [property: JsonPropertyOrder(9), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? CompilerReferences = null,
    [property: JsonPropertyOrder(10), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool CompilerReferencesComplete = false,
    [property: JsonPropertyOrder(2), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? CompileGlobs = null,
    [property: JsonPropertyOrder(4), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? PackOutputFiles = null,
    [property: JsonPropertyOrder(5), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PublishDirectory = null)
{
    internal ProjectConfiguration ForTarget(string target) => target switch
    {
        "Pack" when PackOutputFiles is { Length: > 0 } => this with
        {
            OutputFiles = (OutputFiles ?? []).Concat(PackOutputFiles).Distinct(StringComparer.Ordinal).ToArray()
        },
        "Publish" when PublishDirectory is not null => this with
        {
            OutputDirectories = OutputDirectories.Append(PublishDirectory).Distinct(StringComparer.Ordinal).ToArray()
        },
        _ => this
    };
}
