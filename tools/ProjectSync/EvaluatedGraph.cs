using System.Collections.Concurrent;
using Microsoft.Build.Graph;

namespace RulesMSBuild.ProjectSync;

internal sealed class EvaluationInventory(bool declaredContract)
{
    internal ConcurrentDictionary<string, string[]> Inputs { get; } = new();
    internal ConcurrentDictionary<string, string[]> FixedInputs { get; } = new();
    internal ConcurrentDictionary<string, string[]> Outputs { get; } = new();
    internal ConcurrentDictionary<string, string> DirectoryBuildPaths { get; } = new(StringComparer.Ordinal);
    internal ConcurrentDictionary<string, byte>? VerifiedDirectories { get; } = declaredContract ? null : new(StringComparer.Ordinal);
    internal ConcurrentDictionary<string, byte> Definitions { get; } = new();
    internal ConcurrentDictionary<string, byte> EvaluationProducers { get; } = new();
    internal ConcurrentDictionary<string, byte> CustomRestoreDocuments { get; } = new();
    internal ConcurrentDictionary<string, byte> CompilerSources { get; } = new();
    internal ConcurrentDictionary<string, byte> ReviewedReferenceDocuments { get; } = new(StringComparer.Ordinal);
    internal ConcurrentDictionary<string, bool> StandardNetSdkProjects { get; } = new(StringComparer.Ordinal);
    internal ProjectAssetsCache AssetsCache { get; } = new();
}

internal sealed record EvaluationSettings(
    SyncOptions Options, string SdkRoot, bool Solution, Dictionary<string, string> Properties,
    Dictionary<string, string> EvaluationProperties, GraphEvaluationWorkspace? Restored);

internal sealed record RestoreEligibility(
    bool LockedStaticRestore, HashSet<string> PackageIdentities, bool StandardSdkRestore, bool PlainReferences, bool GroupRestore);

internal sealed class EvaluatedGraph(
    EvaluationSettings settings, EvaluationInventory inventory, RestoreEligibility eligibility, ProjectGraph graph)
{
    private readonly Dictionary<ProjectGraphNode, string> nodeKeys = graph.ProjectNodes.ToDictionary(
        node => node, node => ConfiguredProjectKey.Create(node.ProjectInstance));
    private readonly Dictionary<ProjectGraphNode, HashSet<ProjectGraphNode>> dependencyClosure = new();

    internal string Root => settings.Options.Root;
    internal string Sdk => settings.Options.Sdk;
    internal string SdkRoot => settings.SdkRoot;
    internal string[] Entries => settings.Options.Entries;
    internal string Entry => WorkspaceView.Safe(Entries[0]);
    internal bool Solution => settings.Solution;
    internal Dictionary<string, string> Properties => settings.Properties;
    internal Dictionary<string, string> EvaluationProperties => settings.EvaluationProperties;
    internal bool PackageBuild => settings.Options.PackageBuild;
    internal bool LockedStaticRestore => eligibility.LockedStaticRestore;
    internal HashSet<string> PackageIdentities => eligibility.PackageIdentities;
    internal GraphEvaluationWorkspace? Restored => settings.Restored;
    internal ProjectGraph Graph => graph;
    internal ConcurrentDictionary<string, string[]> Inputs => inventory.Inputs;
    internal ConcurrentDictionary<string, string[]> FixedInputs => inventory.FixedInputs;
    internal ConcurrentDictionary<string, string[]> Outputs => inventory.Outputs;
    internal ConcurrentDictionary<string, byte> Definitions => inventory.Definitions;
    internal ConcurrentDictionary<string, byte> EvaluationProducers => inventory.EvaluationProducers;
    internal ConcurrentDictionary<string, byte> CustomRestoreDocuments => inventory.CustomRestoreDocuments;
    internal ConcurrentDictionary<string, byte> CompilerSources => inventory.CompilerSources;
    internal ProjectAssetsCache AssetsCache => inventory.AssetsCache;
    internal bool StandardSdkRestore => eligibility.StandardSdkRestore;
    internal bool PlainReferences => eligibility.PlainReferences;
    internal bool Grouped => settings.Options.GroupPlan is not null;
    internal bool GroupRestore => eligibility.GroupRestore;

    internal string Key(ProjectGraphNode node) => nodeKeys[node];

    internal bool HasReviewedReferenceDocuments(ProjectGraphNode node) => inventory.ReviewedReferenceDocuments.ContainsKey(Key(node));

    internal bool IsStandardNetSdk(ProjectGraphNode node) =>
        inventory.StandardNetSdkProjects.TryGetValue(node.ProjectInstance.FullPath, out var standard) && standard;

    internal void ClearVerifiedDirectories() => inventory.VerifiedDirectories?.Clear();

    internal string Relative(string path) =>
        ToRelative(Root, path, inventory.DirectoryBuildPaths, inventory.VerifiedDirectories);

    internal static string ToRelative(
        string root,
        string path,
        ConcurrentDictionary<string, string> directoryBuildPaths,
        ConcurrentDictionary<string, byte>? verifiedDirectories)
    {
        if (RelativePathComponents.IsDirectoryBuildProbe(path))
        {
            path = directoryBuildPaths.GetOrAdd(path, RelativePathComponents.AuthoredDirectoryBuildPath);
        }
        var full = Path.GetFullPath(path);
        var relative = WorkspaceView.Safe(RelativePathComponents.LogicalRelative(root, full));
        // A declared JSON contract stages files Bazel already resolved. Only
        // workspace publication needs to synthesize root-package labels.
        if (verifiedDirectories is null)
        {
            return relative;
        }
        var parent = Path.GetDirectoryName(full);
        List<string>? uncheckedParents = null;
        while (parent is not null && !RelativePathComponents.NativeComparer.Equals(parent, root))
        {
            if (verifiedDirectories.ContainsKey(parent))
            {
                break;
            }
            if (File.Exists(Path.Combine(parent, "BUILD")) || File.Exists(Path.Combine(parent, "BUILD.bazel")))
            {
                throw new InvalidDataException("Graph sync requires a root Bazel package: " + relative);
            }
            uncheckedParents ??= [];
            uncheckedParents.Add(parent);
            parent = Path.GetDirectoryName(parent);
        }
        if (uncheckedParents is not null)
        {
            foreach (var directory in uncheckedParents)
            {
                verifiedDirectories.TryAdd(directory, 0);
            }
        }
        return relative;
    }

    internal IEnumerable<ProjectGraphNode> Dependencies(ProjectGraphNode node)
    {
        if (dependencyClosure.TryGetValue(node, out var existing))
        {
            return existing;
        }
        var seen = new HashSet<ProjectGraphNode>();
        var pending = new Stack<ProjectGraphNode>(node.ProjectReferences);
        while (pending.TryPop(out var dependency))
        {
            if (seen.Add(dependency))
            {
                foreach (var child in dependency.ProjectReferences)
                {
                    pending.Push(child);
                }
            }
        }
        dependencyClosure.Add(node, seen);
        return seen;
    }
}
