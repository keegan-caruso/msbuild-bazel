using System.Text.Json;

namespace RulesMSBuild.GraphBuild;

// ProjectSync supplies one authoritative graph. Keep the original selectors and
// definition digests, including the ones needed to restore external projects.
internal sealed record ProjectSelection(string[] Entries, string[] Projects, Dictionary<string, ExternalProject> ExternalProjects)
{
    internal static void Write(string contractPath, string selectionPath, string output)
    {
        var contract = JsonSerializer.Deserialize<GraphContract>(File.ReadAllText(contractPath))
            ?? throw new InvalidDataException("Missing graph contract");
        var selection = JsonSerializer.Deserialize<ProjectSelection>(File.ReadAllText(selectionPath))
            ?? throw new InvalidDataException("Missing project selection");
        if (contract.Restore is not null || contract.EntryProperties?.Count > 0 ||
            contract.PackageDigests?.Length > 0 && contract.PartitionReferences is null ||
            contract.EvaluationReuseInputs is not null || contract.InputTrees?.Count > 0 || contract.ToolProperties?.Count > 0 ||
            contract.ExternalProjects is not null)
        {
            throw new InvalidDataException("Project selection requires a plain SDK graph with fresh Restore");
        }
        var projects = new Dictionary<string, ProjectContract>(StringComparer.Ordinal);
        var definitions = contract.DefinitionDigests ?? [];
        var inputs = contract.SharedInputs.ToHashSet(StringComparer.Ordinal);
        foreach (var path in selection.Projects)
        {
            if (!contract.Projects.TryGetValue(path, out var project) || !path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
                project.Configurations is not { Length: 1 } configurations || !definitions.ContainsKey(path))
            {
                throw new InvalidDataException("Expected one synchronized C# configuration: " + path);
            }
            var configuration = configurations[0];
            if (!configuration.ReferenceBoundary || configuration.ImplementationDependencies?.Length > 0 ||
                configuration.OutputFiles?.Length > 0 || configuration.CompileGlobs?.Length > 0 ||
                configuration.ReplayOmissions?.Length > 0 || project.CompileGlobs?.Length > 0)
            {
                throw new InvalidDataException("Project requires a standard reference boundary: " + path);
            }
            if (selection.ExternalProjects.TryGetValue(path, out var external))
            {
                project = project with
                {
                    Inputs = project.Inputs.Where(definitions.ContainsKey).ToArray()
                };
                configuration = configuration with
                {
                    Inputs = configuration.Inputs.Where(definitions.ContainsKey).Concat(external.Inputs()).ToArray()
                };
            }
            inputs.UnionWith(project.Inputs);
            inputs.UnionWith(configuration.Inputs);
            projects.Add(path, project with
            {
                Configurations = [configuration]
            });
        }
        if (selection.Entries.Length == 0 || selection.Entries.Any(path => !projects.ContainsKey(path) || selection.ExternalProjects.ContainsKey(path)) ||
            selection.ExternalProjects.Keys.Any(path => !projects.ContainsKey(path)))
        {
            throw new InvalidDataException("Project selection requires owned entries and reachable external projects");
        }
        var selected = contract with
        {
            Entry = selection.Entries[0],
            Entries = selection.Entries,
            Projects = projects,
            DefinitionDigests = definitions.Where(pair => inputs.Contains(pair.Key)).ToDictionary(StringComparer.Ordinal),
            PartitionReferences = contract.PartitionReferences?.Where(pair => projects.ContainsKey(pair.Key)).ToDictionary(StringComparer.Ordinal),
            ExternalProjects = selection.ExternalProjects
        };
        File.WriteAllText(output, JsonSerializer.Serialize(selected));
    }
}
