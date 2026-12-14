using System.Text.Json;
using Microsoft.Build.Execution;

namespace RulesMSBuild.GraphBuild;

internal static class PartitionReferences
{
    internal static GraphContract Prepare(GraphContract contract)
    {
        if (contract.PartitionReferences is not { } edges || contract.ExternalProjects is not { Count: > 0 } external)
        {
            return contract;
        }
        var products = external.Values.ToDictionary(binding => binding.Implementation, StringComparer.Ordinal);
        foreach (var (path, binding) in external)
        {
            var outputs = contract.Projects[path].Configurations!.Single().OutputDirectories;
            if (edges[path].Any(child => !external.ContainsKey(child)) ||
                !outputs.Contains(Path.GetDirectoryName(binding.Implementation)) ||
                binding.Reference.Length > 0 && !outputs.Any(directory => binding.Reference.StartsWith(directory + "/", StringComparison.Ordinal)) ||
                binding.Symbols.Length > 0 && binding.Symbols != Path.ChangeExtension(binding.Implementation, ".pdb"))
            {
                throw new InvalidDataException("Invalid external reference boundary: " + path);
            }
        }
        foreach (var (path, project) in contract.Projects)
        {
            if (external.ContainsKey(path))
            {
                continue;
            }
            var copies = project.Configurations!.Single().DependencyCopies;
            foreach (var (destination, producer) in copies ?? [])
            {
                if (products.TryGetValue(producer, out var binding))
                {
                    copies![destination] = binding.InputPath;
                }
            }
        }
        // Every external byte participates in snapshot identity even though its
        // producer is no longer a ProjectGraph node in this invocation.
        return contract with
        {
            OwnedOnly = true,
            SharedInputs = contract.SharedInputs.Concat(external.Values.SelectMany(binding => binding.Inputs())).ToArray()
        };
    }

    internal static void Bind(ProjectInstance project, GraphContract contract, ContractFiles files)
    {
        var path = RelativePathComponents.LogicalRelative(files.Root, project.FullPath);
        var external = contract.ExternalProjects!;
        var edges = contract.PartitionReferences![path];
        var local = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in project.GetItems("ProjectReference").ToArray())
        {
            var child = RelativePathComponents.LogicalRelative(files.Root, item.GetMetadataValue("FullPath"));
            if (!edges.Contains(child))
            {
                throw new InvalidDataException("Unsynchronized project reference: " + child);
            }
            if (external.ContainsKey(child))
            {
                project.RemoveItem(item);
            }
            else
            {
                local.Add(child);
            }
        }
        // The synchronized list already includes SDK transitive references.
        // Prevent ResolvePackageAssets from adding their project paths back.
        if (!project.GetPropertyValue("DisableTransitiveProjectReferences").Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            project.SetProperty("DisableTransitiveProjectReferences", "true");
        }
        foreach (var child in edges)
        {
            if (!external.TryGetValue(child, out var product))
            {
                if (!local.Contains(child))
                {
                    project.AddItem("ProjectReference", files.Resolve(child));
                }
                continue;
            }
            if (product.Framework != project.GetPropertyValue("TargetFramework"))
            {
                throw new InvalidDataException("Mismatched partition framework: " + child);
            }
            var metadata = new Dictionary<string, string>
            {
                ["MSBuildSourceProjectFile"] = files.Resolve(child),
                ["ReferenceSourceTarget"] = "ProjectReference",
                ["OriginalItemSpec"] = Path.GetRelativePath(Path.GetDirectoryName(project.FullPath)!, files.Resolve(child)),
            };
            if (product.Reference.Length > 0)
            {
                metadata["ReferenceAssembly"] = files.Resolve(product.ReferenceInput);
            }
            project.AddItem("_ResolvedProjectReferencePaths", files.Resolve(product.InputPath), metadata);
        }
    }

    internal static void Stage(GraphInputs inputs, GraphContract contract, Dictionary<string, ExternalProject> external)
    {
        if (inputs.Graph.ProjectNodes.Count + external.Count != contract.Projects.Count || inputs.Graph.ProjectNodes.Any(inputs.IsExternal))
        {
            throw new InvalidDataException("Expected exactly the owned partition projects");
        }
        var products = external.Values.ToDictionary(binding => binding.Implementation, StringComparer.Ordinal);
        foreach (var (path, binding) in external)
        {
            if (!binding.ResolveDependencies)
            {
                continue;
            }
            var copies = contract.Projects[path].Configurations!.Single().DependencyCopies;
            var names = JsonSerializer.Deserialize<string[]>(File.ReadAllText(inputs.Files.Resolve(binding.IndexPath)))
                ?? throw new InvalidDataException("Missing external copy index");
            foreach (var name in names.Where(name => name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
            {
                var destination = Path.Combine(Path.GetDirectoryName(binding.Implementation)!, name);
                if (Path.GetFileName(name) != name || copies?.GetValueOrDefault(destination) is not { } source ||
                    !products.TryGetValue(source, out var dependency))
                {
                    throw new InvalidDataException("Unexpected partition copy: " + destination);
                }
                File.Copy(inputs.Files.Resolve(dependency.InputPath), inputs.Files.Resolve(".graph-refs/" + destination));
            }
        }
    }
}
