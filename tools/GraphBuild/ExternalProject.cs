using System.Text.Json;

namespace RulesMSBuild.GraphBuild;

internal sealed record ExternalProject(string Framework, string Implementation, string Reference, string Symbols, bool ResolveDependencies = false, bool ReferenceOnly = false)
{
    internal string InputPath => ".graph-refs/" + Implementation;

    internal string ReferenceInput => ResolveDependencies && !ReferenceOnly && Reference.Length > 0 ? ".graph-refs/" + Reference : InputPath;
    internal string DependenciesPath => InputPath + ".references.json";
    internal string IndexPath => InputPath + ".copies.json";

    internal IEnumerable<string> Inputs()
    {
        yield return InputPath;
        if (ReferenceOnly)
        {
            yield return DependenciesPath;
        }
        else if (ResolveDependencies)
        {
            yield return IndexPath;
            if (Reference.Length > 0)
            {
                yield return ReferenceInput;
            }
        }
    }

    internal static void Stage(GraphInputs inputs, Dictionary<string, ExternalProject> external)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var resolve = inputs.Graph.ProjectNodes.Any(node =>
            node.ProjectInstance.GetPropertyValue("DisableTransitiveProjectReferences").Equals("true", StringComparison.OrdinalIgnoreCase));
        var byPath = external.Values.ToDictionary(binding => binding.Implementation, StringComparer.Ordinal);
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
            if (!external.TryGetValue(relative, out var binding))
            {
                continue;
            }
            if (!seen.Add(relative) || binding.Framework != project.GetPropertyValue("TargetFramework") ||
                !project.GetPropertyValue("OutputType").Equals("Library", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("External project configuration mismatch: " + relative);
            }
            if ((binding.Symbols.Length > 0 && binding.Symbols != Path.ChangeExtension(binding.Implementation, ".pdb")) ||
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
            void Install(string property, string declared, string input)
            {
                var path = inputs.Files.Resolve(declared);
                if (!inputs.OwnsOutput(node, path) ||
                    path != Path.GetFullPath(project.GetPropertyValue(property), Path.GetDirectoryName(project.FullPath)!))
                {
                    throw new InvalidDataException("Unexpected external " + property + ": " + relative);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.Copy(inputs.Files.Resolve(input), path);
            }
            Install("TargetPath", binding.Implementation, binding.InputPath);
            if (binding.Reference.Length != 0)
            {
                Install("TargetRefPath", binding.Reference, binding.ReferenceInput);
            }
            if (binding.ResolveDependencies)
            {
                // ResolveAssemblyReference probes beside the implementation when
                // transitive ProjectReferences are disabled. Only expose copies
                // actually selected by the producer and allowed by its contract.
                var names = JsonSerializer.Deserialize<string[]>(File.ReadAllText(inputs.Files.Resolve(binding.IndexPath)))
                    ?? throw new InvalidDataException("Missing external copy index");
                foreach (var name in names)
                {
                    if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    var destination = binding.Implementation[..(binding.Implementation.LastIndexOf('/') + 1)] + name;
                    if (Path.GetFileName(name) != name || !inputs.OwnsOutput(node, inputs.Files.Resolve(destination)) ||
                        inputs.For(node).DependencyCopies?.GetValueOrDefault(destination) is not { } producer ||
                        !byPath.TryGetValue(producer, out var dependency))
                    {
                        throw new InvalidDataException("Unexpected external dependency copy: " + destination);
                    }
                    File.Copy(inputs.Files.Resolve(dependency.InputPath), inputs.Files.Resolve(destination));
                }
            }
        }
        if (!seen.SetEquals(external.Keys))
        {
            throw new InvalidDataException("Unused external projects");
        }
    }
}
