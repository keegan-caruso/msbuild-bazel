using System.Reflection;
using Microsoft.Build.Execution;

namespace RulesMSBuild.GraphBuild;

internal static class PartitionBinding
{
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
        var directCompilerReferences = project.GetPropertyValue("DisableTransitiveProjectReferences").Equals("true", StringComparison.OrdinalIgnoreCase);
        // The synchronized list already includes SDK transitive references.
        // Prevent ResolvePackageAssets from adding their project paths back.
        if (!directCompilerReferences)
        {
            project.SetProperty("DisableTransitiveProjectReferences", "true");
        }
        if ((!contract.GroupReferenceOnly || directCompilerReferences) && direct.Any(child => external[child].ReferenceOnly))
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
            var candidates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var child in contract.PartitionReferences![path])
            {
                if (!external.TryGetValue(child, out var reference) ||
                    !candidates.TryAdd(Path.GetFileNameWithoutExtension(reference.Implementation), child))
                {
                    throw new InvalidDataException("Missing or ambiguous partition dependency: " + child);
                }
            }
            foreach (var name in PartitionMetadata.ReadDependencies(files, product, cache).Names)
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
                    ["Version"] = identity.Version?.ToString() ?? throw new InvalidDataException("Missing assembly version: " + dll),
                };
                // Preserve SDK runtime resolution without making an indirect
                // reference visible to the C# compiler.
                project.AddItem("ReferenceDependencyPaths", dll, metadata);
                project.AddItem("ReferenceCopyLocalPaths", dll, metadata);
                queue.Enqueue(child);
            }
        }
    }
}
