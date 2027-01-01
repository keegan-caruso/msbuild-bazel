using System.Text.Json;

namespace RulesMSBuild.GraphBuild;

internal static class ExternalProjects
{
    internal static void StageDependencyCopies(
        ContractFiles files,
        ExternalProject binding,
        IReadOnlyDictionary<string, string>? copies,
        IReadOnlyDictionary<string, ExternalProject> products,
        string destinationPrefix,
        Func<string, bool>? isAllowedDestination,
        string errorPrefix)
    {
        var names = JsonSerializer.Deserialize<string[]>(File.ReadAllText(files.Resolve(binding.IndexPath)))
            ?? throw new InvalidDataException("Missing external copy index");
        var slash = binding.Implementation.LastIndexOf('/');
        var directoryPrefix = slash < 0 ? "" : binding.Implementation[..(slash + 1)];
        foreach (var name in names)
        {
            if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var destination = directoryPrefix + name;
            var target = files.Resolve(destinationPrefix + destination);
            if (Path.GetFileName(name) != name ||
                (isAllowedDestination is not null && !isAllowedDestination(target)) ||
                copies?.GetValueOrDefault(destination) is not { } source ||
                !products.TryGetValue(source, out var dependency))
            {
                throw new InvalidDataException(errorPrefix + destination);
            }
            File.Copy(files.Resolve(dependency.InputPath), target);
        }
    }

    internal static void Stage(GraphInputs inputs, Dictionary<string, ExternalProject> external)
    {
        var seen = new HashSet<(string Path, string Framework)>();
        var resolve = inputs.Graph.ProjectNodes.Any(node =>
            node.ProjectInstance.GetPropertyValue("DisableTransitiveProjectReferences").Equals("true", StringComparison.OrdinalIgnoreCase));
        var byPath = external.Values.SelectMany(project => project.Configurations())
            .ToDictionary(binding => binding.Implementation, StringComparer.Ordinal);
        foreach (var node in inputs.Graph.ProjectNodes)
        {
            var relative = inputs.Relative(node);
            var project = node.ProjectInstance;
            if (project.GetItems("ProjectReference").Any(item =>
                item.GetMetadataValue("OutputItemType") != "" || item.GetMetadataValue("Targets") != "" ||
                item.GetMetadataValue("ReferenceOutputAssembly") is not ("" or "true") ||
                item.GetMetadataValue("Private") is not ("" or "true")))
            {
                throw new InvalidDataException("Unsupported external ProjectReference metadata: " + relative);
            }
            if (!external.TryGetValue(relative, out var producer) || project.GetPropertyValue("IsCrossTargetingBuild") == "true")
            {
                continue;
            }
            var framework = project.GetPropertyValue("TargetFramework");
            var binding = producer.Configurations().SingleOrDefault(candidate => candidate.Framework == framework);
            if (binding is null || !seen.Add((relative, framework)) ||
                !project.GetPropertyValue("OutputType").Equals("Library", StringComparison.OrdinalIgnoreCase) &&
                !GraphProjectKind.IsReferenceExecutable(project))
            {
                throw new InvalidDataException("External project configuration mismatch: " + relative);
            }
            if ((binding.Symbols.Length > 0 && binding.Symbols != Path.ChangeExtension(binding.Implementation, ".pdb").Replace('\\', '/')) ||
                project.GetPropertyValue("ProduceReferenceAssembly").Equals("true", StringComparison.OrdinalIgnoreCase) !=
                (binding.Reference.Length != 0) || project.GetPropertyValue("DocumentationFile").Length != 0 ||
                project.GetItems("PackageReference").Count != 0 || project.GetItems("ProjectReference").Any(item =>
                    !external.ContainsKey(RelativePathComponents.LogicalRelative(inputs.Files.Root, item.GetMetadataValue("FullPath")))))
            {
                throw new InvalidDataException("Unsupported external project outputs or dependency closure: " + relative);
            }
            if (resolve && node.ProjectReferences.Count != 0 && !binding.ResolveDependencies)
            {
                throw new InvalidDataException("Missing external assembly resolution inputs: " + relative);
            }
            void CopyInput(string input, string path)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.Copy(inputs.Files.Resolve(input), path);
            }
            void Install(string property, string declared, string input)
            {
                var path = inputs.Files.Resolve(declared);
                if (!inputs.OwnsOutput(node, path) ||
                    path != Path.GetFullPath(project.GetPropertyValue(property), Path.GetDirectoryName(project.FullPath)!))
                {
                    throw new InvalidDataException("Unexpected external " + property + ": " + relative);
                }
                CopyInput(input, path);
            }
            Install("TargetPath", binding.Implementation, binding.InputPath);
            if (binding.Packaging && binding.Symbols.Length != 0)
            {
                CopyInput(".graph-refs/" + binding.Symbols, inputs.Files.Resolve(binding.Symbols));
            }
            if (binding.Reference.Length != 0)
            {
                Install("TargetRefPath", binding.Reference, binding.ReferenceInput);
            }
            if (binding.ResolveDependencies)
            {
                // ResolveAssemblyReference probes beside the implementation when
                // transitive ProjectReferences are disabled. Only expose copies
                // actually selected by the producer and allowed by its contract.
                StageDependencyCopies(
                    inputs.Files,
                    binding,
                    inputs.For(node).DependencyCopies,
                    byPath,
                    destinationPrefix: "",
                    isAllowedDestination: target => inputs.OwnsOutput(node, target),
                    errorPrefix: "Unexpected external dependency copy: ");
            }
        }
        if (!seen.Select(configuration => configuration.Path).ToHashSet(StringComparer.Ordinal).SetEquals(external.Keys))
        {
            throw new InvalidDataException("Unused external projects");
        }
    }
}
