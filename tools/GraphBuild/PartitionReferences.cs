using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Microsoft.Build.Execution;

namespace RulesMSBuild.GraphBuild;

internal sealed class PartitionReferenceCache
{
    internal ConcurrentDictionary<string, PartitionReferences.Dependencies> Dependencies { get; } = new(StringComparer.Ordinal);
    internal ConcurrentDictionary<string, AssemblyName> AssemblyNames { get; } = new(StringComparer.Ordinal);
}

internal static class PartitionReferences
{
    internal sealed record Dependencies(string[] Names, Dictionary<string, string> Versions);

    internal static string RuntimeIdentity(string path, Dictionary<string, string>? cache = null)
    {
        if (cache is not null && cache.TryGetValue(path, out var existing))
        {
            return existing;
        }
        var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
        var identity = $"{AssemblyName.GetAssemblyName(path).FullName}|{version.FileMajorPart}.{version.FileMinorPart}.{version.FileBuildPart}.{version.FilePrivatePart}";
        cache?.Add(path, identity);
        return identity;
    }

    // Only the runtime identity of a private transitive DLL reaches deps.json.
    // Keep the full input for direct, compiler-selected or publicly exposed types.
    internal static IEnumerable<string> Unused(GraphContract contract, ContractFiles files, Dictionary<string, string> indirect, Dictionary<string, string>? identityCache = null)
    {
        var external = contract.ExternalProjects!;
        var owned = contract.Projects.Single(p => !external.ContainsKey(p.Key));
        var configuration = owned.Value.Configurations!.Single();
        if (!configuration.CompilerReferencesComplete || contract.PartitionReferences is null)
        {
            yield break;
        }
        var covered = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var binding in external.Values.Where(b => b.ReferenceOnly))
        {
            foreach (var (child, identity) in ReadDependencies(files, binding, cache: null).Versions)
            {
                covered[child] = covered.TryGetValue(child, out var existing) && existing != identity ? "" : identity;
            }
        }
        // Inspect only direct and transitively exposed reference assemblies so
        // unused.txt never depends on metadata of an assembly it marks unused.
        var exposed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var byAssembly = external.ToLookup(
            pair => Path.GetFileNameWithoutExtension(pair.Value.Implementation),
            pair => pair.Key,
            StringComparer.OrdinalIgnoreCase);
        var inspect = new Queue<string>(contract.PartitionReferences[owned.Key].Where(external.ContainsKey));
        foreach (var compilerRef in configuration.CompilerReferences?.Keys ?? Enumerable.Empty<string>())
        {
            if (external.ContainsKey(compilerRef))
            {
                inspect.Enqueue(compilerRef);
            }
        }
        var inspected = new HashSet<string>(StringComparer.Ordinal);
        while (inspect.Count > 0)
        {
            var path = inspect.Dequeue();
            if (!inspected.Add(path) || !external[path].ReferenceOnly)
            {
                continue;
            }
            using var image = new PEReader(File.OpenRead(files.Resolve(external[path].ReferenceInput)));
            var metadata = image.GetMetadataReader();
            foreach (var handle in metadata.AssemblyReferences)
            {
                var name = metadata.GetString(metadata.GetAssemblyReference(handle).Name);
                exposed.Add(name);
                foreach (var child in byAssembly[name])
                {
                    inspect.Enqueue(child);
                }
            }
        }
        foreach (var (path, input) in indirect)
        {
            var binding = external[path];
            if (configuration.CompilerReferences?.ContainsKey(path) != true &&
                !exposed.Contains(Path.GetFileNameWithoutExtension(binding.Implementation)) &&
                covered.TryGetValue(path, out var version) && version.Length > 0 &&
                version == RuntimeIdentity(files.Resolve(binding.ReferenceInput), identityCache))
            {
                yield return input;
            }
        }
    }

    private static Dependencies ReadDependencies(ContractFiles files, ExternalProject binding, PartitionReferenceCache? cache)
    {
        if (cache is not null)
        {
            return cache.Dependencies.GetOrAdd(binding.DependenciesPath, _ => LoadDependencies(files, binding));
        }
        return LoadDependencies(files, binding);
    }

    private static Dependencies LoadDependencies(ContractFiles files, ExternalProject binding) =>
        JsonSerializer.Deserialize<Dependencies>(File.ReadAllText(files.Resolve(binding.DependenciesPath)))
            ?? throw new InvalidDataException("Missing assembly references: " + binding.Implementation);

    // Implementation IL can mention libraries absent from the public surface.
    // Persist assembly names in metadata order so a body edit that keeps the
    // same dependencies leaves the consumer action and its deps.json stable.
    internal static void WriteDependencies(string assembly, string[] candidates, string destination, Dictionary<string, string> versions)
    {
        using var image = new PEReader(File.OpenRead(assembly));
        var metadata = image.GetMetadataReader();
        var projects = candidates.Where(path => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name))
            .Where(projects.Contains);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.WriteAllText(destination, JsonSerializer.Serialize(new Dependencies(names.ToArray(), versions)));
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
            var configuration = project.Configurations!.Single();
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

    internal static void Bind(ProjectInstance project, GraphContract contract, ContractFiles files, PartitionReferenceCache? cache = null)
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
            BindRuntimeDependencies(project, files, contract, direct, cache);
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

    private static void BindRuntimeDependencies(ProjectInstance project, ContractFiles files, GraphContract contract, List<string> direct, PartitionReferenceCache? cache)
    {
        var external = contract.ExternalProjects!;
        var seen = direct.ToHashSet(StringComparer.Ordinal);
        var queue = new Queue<string>(direct);
        while (queue.Count > 0)
        {
            var path = queue.Dequeue();
            var product = external[path];
            if (!product.ReferenceOnly)
            {
                continue;
            }
            var candidates = contract.PartitionReferences![path].ToDictionary(
                child => Path.GetFileNameWithoutExtension(external[child].Implementation), StringComparer.OrdinalIgnoreCase);
            foreach (var name in ReadDependencies(files, product, cache).Names)
            {
                if (!candidates.TryGetValue(name, out var child) || !seen.Add(child))
                {
                    continue;
                }
                if (external[child].Reference.Length == 0)
                {
                    throw new InvalidDataException("Expected a reference assembly: " + child);
                }
                var dll = files.Resolve(external[child].InputPath);
                var identity = cache is not null
                    ? cache.AssemblyNames.GetOrAdd(dll, AssemblyName.GetAssemblyName)
                    : AssemblyName.GetAssemblyName(dll);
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
                queue.Enqueue(child);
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
            ExternalProjects.StageDependencyCopies(
                inputs.Files,
                binding,
                contract.Projects[path].Configurations!.Single().DependencyCopies,
                products,
                destinationPrefix: ".graph-refs/",
                isAllowedDestination: null,
                errorPrefix: "Unexpected partition copy: ");
        }
    }
}
