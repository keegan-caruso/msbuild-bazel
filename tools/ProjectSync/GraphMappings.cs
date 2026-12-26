using System.Collections.Concurrent;
using Microsoft.Build.Construction;

namespace RulesMSBuild.ProjectSync;

// Graph execution retains targets. Mappings attest their input contract rather
// than replacing MSBuild target execution.
internal sealed class GraphMappings
{
    private readonly Mappings mappings;
    private readonly ConcurrentDictionary<(string FullPath, ProjectBinding Binding), string[]> verifiedInputs = new();

    internal GraphMappings(string? path)
    {
        mappings = Mappings.Read(path);
        if (mappings.ProjectDefaults.Properties.Keys.Any(MSBuildPolicy.IsOwnedMappingProperty))
        {
            throw new InvalidDataException("Graph paths and Restore sources are controlled by declared inputs");
        }
    }

    internal Dictionary<string, CppCliHelper> CppCliHelpers => mappings.CppCliHelpers;

    internal PartitionOptions? Partitioning => mappings.Partitioning;

    internal Dictionary<string, Dictionary<string, string>> EntryProperties => mappings.EntryProperties;

    internal Dictionary<string, string> Properties => mappings.ProjectDefaults.Properties;

    internal ProjectBinding ForProject(string project, string framework = "")
    {
        var binding = mappings.ForProject(project);
        return binding.FrameworkOverrides.GetValueOrDefault(framework) ?? binding;
    }

    internal string[] Inputs(ProjectRootElement document, string logical, ProjectBinding binding) =>
        verifiedInputs.GetOrAdd((document.FullPath, binding), _ => ComputeInputs(document, logical, binding));

    private static string[] ComputeInputs(ProjectRootElement document, string logical, ProjectBinding binding)
    {
        if (!binding.Documents.TryGetValue(logical, out var contract))
        {
            if (document.Targets.Count != 0 || document.UsingTasks.Count != 0)
            {
                throw new InvalidDataException("Graph custom targets/tasks require reviewed documents mappings: " + logical);
            }
            return [];
        }
        var digest = FileDigests.Sha256Lower(document.FullPath);
        if (contract.Sha256 != digest || !document.Targets.Select(target => target.Name).ToHashSet(StringComparer.Ordinal).SetEquals(contract.Targets) ||
            !document.UsingTasks.Select(task => task.TaskName).ToHashSet(StringComparer.Ordinal).SetEquals(contract.Tasks))
        {
            throw new InvalidDataException("Custom document contract changed: " + logical);
        }
        return contract.Inputs.Select(WorkspaceView.Safe).ToArray();
    }
}
