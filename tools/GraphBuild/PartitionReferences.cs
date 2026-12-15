using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Microsoft.Build.Execution;

namespace RulesMSBuild.GraphBuild;

internal static class PartitionReferences
{
    // Implementation IL can mention libraries absent from the public surface.
    // Persist assembly names in metadata order so a body edit that keeps the
    // same dependencies leaves the consumer action and its deps.json stable.
    internal static void WriteDependencies(string assembly, string[] candidates, string destination)
    {
        using var image = new PEReader(File.OpenRead(assembly));
        var metadata = image.GetMetadataReader();
        var projects = candidates.Where(path => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name))
            .Where(projects.Contains);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.WriteAllText(destination, JsonSerializer.Serialize(names));
    }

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
            var configuration = project.Configurations!.Single();
            // External reference assemblies are now declared Bazel inputs.
            // Preserve the exact compiler selection qualified by ProjectSync.
            if (configuration.CompilerReferences is { } references)
            {
                foreach (var (producer, artifact) in references)
                {
                    if (external.TryGetValue(producer, out var binding))
                    {
                        if (artifact != (binding.Reference.Length > 0 ? binding.Reference : binding.Implementation))
                        {
                            throw new InvalidDataException("Unexpected external compiler reference: " + producer);
                        }
                        references[producer] = binding.ReferenceInput;
                    }
                }
            }
            var copies = configuration.DependencyCopies;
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
        var direct = new List<string>();
        foreach (var item in project.GetItems("ProjectReference").ToArray())
        {
            var child = RelativePathComponents.LogicalRelative(files.Root, item.GetMetadataValue("FullPath"));
            if (!edges.Contains(child))
            {
                throw new InvalidDataException("Unsynchronized project reference: " + child);
            }
            if (external.ContainsKey(child))
            {
                direct.Add(child);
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
        if (direct.Any(child => external[child].ReferenceOnly))
        {
            BindRuntimeDependencies(project, files, contract, direct);
        }
        foreach (var child in edges)
        {
            if (!external.TryGetValue(child, out var product))
            {
                if (!local.Contains(child))
                {
                    project.AddItem("ProjectReference", files.ResolveInput(child));
                }
                continue;
            }
            if (product.Framework != project.GetPropertyValue("TargetFramework"))
            {
                throw new InvalidDataException("Mismatched partition framework: " + child);
            }
            var metadata = new Dictionary<string, string>
            {
                ["MSBuildSourceProjectFile"] = files.ResolveInput(child),
                ["ReferenceSourceTarget"] = "ProjectReference",
                ["OriginalItemSpec"] = Path.GetRelativePath(Path.GetDirectoryName(project.FullPath)!, files.ResolveInput(child)),
            };
            if (product.Reference.Length > 0)
            {
                metadata["ReferenceAssembly"] = files.Resolve(product.ReferenceInput);
            }
            project.AddItem("_ResolvedProjectReferencePaths", files.Resolve(product.InputPath), metadata);
        }
    }

    private static void BindRuntimeDependencies(ProjectInstance project, ContractFiles files, GraphContract contract, List<string> direct)
    {
        var external = contract.ExternalProjects!;
        var seen = direct.ToHashSet(StringComparer.Ordinal);
        foreach (var path in direct)
        {
            var product = external[path];
            if (!product.ReferenceOnly)
            {
                continue;
            }
            var candidates = contract.PartitionReferences![path].ToDictionary(
                child => Path.GetFileNameWithoutExtension(external[child].Implementation), StringComparer.OrdinalIgnoreCase);
            var names = JsonSerializer.Deserialize<string[]>(File.ReadAllText(files.Resolve(product.DependenciesPath)))
                ?? throw new InvalidDataException("Missing assembly references: " + path);
            foreach (var name in names)
            {
                if (!candidates.TryGetValue(name, out var child) || !seen.Add(child))
                {
                    continue;
                }
                if (contract.PartitionReferences[child].Length != 0 || external[child].Reference.Length == 0)
                {
                    throw new InvalidDataException("Expected a leaf reference assembly: " + child);
                }
                var dll = files.Resolve(external[child].InputPath);
                var identity = AssemblyName.GetAssemblyName(dll);
                var metadata = new Dictionary<string, string>
                {
                    ["CopyLocal"] = "true",
                    ["FusionName"] = identity.FullName,
                    ["Version"] = identity.Version!.ToString(),
                };
                // Preserve SDK runtime resolution without making an indirect
                // reference visible to the C# compiler.
                project.AddItem("ReferenceDependencyPaths", dll, metadata);
                project.AddItem("ReferenceCopyLocalPaths", dll, metadata);
            }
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
            if (!binding.ResolveDependencies || binding.ReferenceOnly)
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
