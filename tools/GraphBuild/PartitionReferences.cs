namespace RulesMSBuild.GraphBuild;

internal static class PartitionReferences
{
    internal static ProjectConfiguration Configuration(ProjectContract project, string path) =>
        project.Configurations is [var configuration] ? configuration :
            throw new InvalidDataException("Expected exactly one partition configuration: " + path);

    private static Dictionary<string, ExternalProject> Products(IEnumerable<ExternalProject> bindings)
    {
        var products = new Dictionary<string, ExternalProject>(StringComparer.Ordinal);
        foreach (var binding in bindings)
        {
            if (!products.TryAdd(binding.Implementation, binding))
            {
                throw new InvalidDataException("Duplicate partition implementation: " + binding.Implementation);
            }
        }
        return products;
    }

    internal static GraphContract Prepare(GraphContract contract)
    {
        if (contract.PartitionReferences is not { } edges || contract.ExternalProjects is not { Count: > 0 } external)
        {
            return contract;
        }
        var products = Products(external.Values);
        foreach (var (path, binding) in external)
        {
            var outputs = Configuration(contract.Projects[path], path).OutputDirectories;
            var slash = binding.Implementation.LastIndexOf('/');
            var implDir = slash > 0 ? binding.Implementation[..slash] : "";
            if (edges[path].Any(child => !external.ContainsKey(child)) ||
                !outputs.Contains(implDir, StringComparer.Ordinal) ||
                binding.Reference.Length > 0 && !outputs.Any(directory => binding.Reference.StartsWith(directory + "/", StringComparison.Ordinal)) ||
                binding.Symbols.Length > 0 && binding.Symbols != Path.ChangeExtension(binding.Implementation, ".pdb").Replace('\\', '/'))
            {
                throw new InvalidDataException("Invalid external reference boundary: " + path);
            }
        }
        var projects = new Dictionary<string, ProjectContract>(contract.Projects.Count, StringComparer.Ordinal);
        foreach (var (path, project) in contract.Projects)
        {
            if (external.ContainsKey(path))
            {
                projects.Add(path, project);
                continue;
            }
            var configuration = Configuration(project, path);
            // External reference assemblies are now declared Bazel inputs.
            // Preserve the exact compiler selection qualified by ProjectSync.
            Dictionary<string, string>? updatedReferences = configuration.CompilerReferences;
            if (configuration.CompilerReferences is { } references)
            {
                updatedReferences = new Dictionary<string, string>(references, StringComparer.Ordinal);
                foreach (var (producer, artifact) in references)
                {
                    if (external.TryGetValue(producer, out var binding))
                    {
                        if (artifact != (binding.Reference.Length > 0 ? binding.Reference : binding.Implementation))
                        {
                            throw new InvalidDataException("Unexpected external compiler reference: " + producer);
                        }
                        updatedReferences[producer] = binding.ReferenceInput;
                    }
                }
            }
            Dictionary<string, string>? updatedCopies = configuration.DependencyCopies;
            if (configuration.DependencyCopies is { } copies)
            {
                updatedCopies = new Dictionary<string, string>(copies, StringComparer.Ordinal);
                foreach (var (destination, producer) in copies)
                {
                    if (products.TryGetValue(producer, out var binding))
                    {
                        updatedCopies[destination] = binding.InputPath;
                    }
                }
            }
            projects.Add(path, project with
            {
                Configurations =
                [
                    configuration with
                    {
                        CompilerReferences = updatedReferences,
                        DependencyCopies = updatedCopies
                    }
                ]
            });
        }
        // Verify the declared external inputs even though their
        // producer is no longer a ProjectGraph node in this invocation.
        return contract with
        {
            OwnedOnly = true,
            Projects = projects,
            SharedInputs = contract.SharedInputs.Concat(external.Values.SelectMany(binding => binding.Inputs())).ToArray()
        };
    }

    internal static void Stage(GraphInputs inputs, GraphContract contract, Dictionary<string, ExternalProject> external)
    {
        if (inputs.Graph.ProjectNodes.Count + external.Count != contract.Projects.Count || inputs.Graph.ProjectNodes.Any(inputs.IsExternal))
        {
            throw new InvalidDataException("Expected exactly the owned partition projects");
        }
        var products = Products(external.Values);
        foreach (var (path, binding) in external)
        {
            if (!binding.ResolveDependencies || binding.ReferenceOnly)
            {
                continue;
            }
            ExternalProjects.StageDependencyCopies(
                inputs.Files,
                binding,
                Configuration(contract.Projects[path], path).DependencyCopies,
                products,
                destinationPrefix: ".graph-refs/",
                isAllowedDestination: null,
                errorPrefix: "Unexpected partition copy: ");
        }
    }
}
