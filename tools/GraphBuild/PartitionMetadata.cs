using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;

namespace RulesMSBuild.GraphBuild;

internal sealed class PartitionReferenceCache
{
    internal ConcurrentDictionary<string, PartitionMetadata.Dependencies> Dependencies { get; } = new(StringComparer.Ordinal);
    internal ConcurrentDictionary<string, AssemblyName> AssemblyNames { get; } = new(StringComparer.Ordinal);
}

internal static class PartitionMetadata
{
    internal sealed record Dependencies(string[] Names, Dictionary<string, string> Versions);

    internal static ProjectConfiguration Configuration(ProjectContract project, string path) =>
        project.Configurations is [var configuration] ? configuration :
            throw new InvalidDataException("Expected exactly one partition configuration: " + path);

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
        var candidates = contract.Projects.Where(p => !external.ContainsKey(p.Key)).Take(2).ToArray();
        if (candidates.Length != 1)
        {
            throw new InvalidDataException("Expected exactly one owned partition project");
        }
        var owned = candidates[0];
        var configuration = Configuration(owned.Value, owned.Key);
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
        foreach (var (path, input) in indirect.OrderBy(pair => pair.Value, StringComparer.Ordinal))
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

    internal static Dependencies ReadDependencies(ContractFiles files, ExternalProject binding, PartitionReferenceCache? cache)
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
}
