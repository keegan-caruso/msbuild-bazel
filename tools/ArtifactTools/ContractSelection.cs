using System.Text.Json;
using System.Text.Json.Nodes;

namespace RulesMSBuild.ArtifactTools;

internal static class ContractSelection
{
    internal static void Write(string contractPath, string selectionPath)
    {
        var contract = JsonNode.Parse(File.ReadAllText(contractPath)) as JsonObject
            ?? throw new InvalidDataException("Missing graph contract");
        var selections = JsonNode.Parse(File.ReadAllText(selectionPath)) as JsonObject
            ?? throw new InvalidDataException("Missing project selection");
        foreach (var (output, node) in selections)
        {
            var selection = node as JsonObject ?? throw new InvalidDataException("Invalid project selection: " + output);
            File.WriteAllText(output, Select(contract, selection).ToJsonString());
        }
    }

    private static bool NonEmptyArray(JsonObject obj, string key) =>
        obj[key] is JsonArray array && array.Count > 0;

    private static bool NonEmptyObject(JsonObject obj, string key) =>
        obj[key] is JsonObject child && child.Count > 0;

    private static IEnumerable<string> ExternalInputs(JsonObject external)
    {
        var implementation = external["Implementation"]?.GetValue<string>()
            ?? throw new InvalidDataException("Missing external implementation path");
        var reference = external["Reference"]?.GetValue<string>() ?? "";
        var resolveDependencies = external["ResolveDependencies"]?.GetValue<bool>() ?? false;
        var referenceOnly = external["ReferenceOnly"]?.GetValue<bool>() ?? false;
        var inputPath = ".graph-refs/" + implementation;
        yield return inputPath;
        if (referenceOnly)
        {
            yield return inputPath + ".references.json";
        }
        else if (resolveDependencies)
        {
            yield return inputPath + ".copies.json";
            if (reference.Length > 0)
            {
                yield return ".graph-refs/" + reference;
            }
        }
    }

    private static JsonObject Select(JsonObject contract, JsonObject selection)
    {
        var grouped = selection["Grouped"]?.GetValue<bool>() == true;
        var selectedExternal = selection["ExternalProjects"] as JsonObject ?? new JsonObject();
        if (contract["Restore"] is not null && contract["Restore"]!.GetValueKind() != JsonValueKind.Null ||
            NonEmptyObject(contract, "EntryProperties") ||
            (!grouped && NonEmptyArray(contract, "PackageDigests") && contract["PartitionReferences"] is not JsonObject) ||
            NonEmptyObject(contract, "InputTrees") ||
            NonEmptyObject(contract, "ToolProperties") ||
            (contract["ExternalProjects"] is not null && contract["ExternalProjects"]!.GetValueKind() != JsonValueKind.Null))
        {
            throw new InvalidDataException("Project selection requires a plain SDK graph with fresh Restore");
        }

        var entries = (selection["Entries"] as JsonArray ?? [])
            .Select(item => item!.GetValue<string>())
            .ToArray();
        var selectedProjects = (selection["Projects"] as JsonArray ?? [])
            .Select(item => item!.GetValue<string>())
            .ToArray();
        var sourceProjects = contract["Projects"] as JsonObject
            ?? throw new InvalidDataException("Missing Projects in graph contract");
        var externalProjects = selectedExternal;
        if (grouped)
        {
            if (sourceProjects.Select(pair => pair.Key).Except(selectedProjects, StringComparer.Ordinal).Any())
            {
                throw new InvalidDataException("Evaluated project outside the declared split group closure");
            }
            selectedProjects = selectedProjects.Where(sourceProjects.ContainsKey).Order(StringComparer.Ordinal).ToArray();
            externalProjects = new JsonObject(selectedExternal.Where(pair => sourceProjects.ContainsKey(pair.Key))
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => KeyValuePair.Create(pair.Key, pair.Value?.DeepClone())));
            if (contract["GroupReferenceOnly"]?.GetValue<bool>() == true &&
                contract["PartitionReferences"] is JsonObject edges)
            {
                foreach (var (path, node) in externalProjects)
                {
                    var binding = (JsonObject)node!;
                    var hasDependencies = NonEmptyArray(edges, path);
                    binding["ResolveDependencies"] = hasDependencies;
                    binding["ReferenceOnly"] = hasDependencies;
                }
            }
            if (externalProjects.Count != 0 && NonEmptyArray(contract, "PackageDigests") && contract["PartitionReferences"] is not JsonObject)
            {
                throw new InvalidDataException("Split group builds with locked external projects require qualified partition references");
            }
        }
        var definitions = contract["DefinitionDigests"] as JsonObject ?? new JsonObject();
        var definitionKeys = definitions.Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        var stagedSources = (selection["StagedSources"] as JsonArray ?? [])
            .Select(item => item!.GetValue<string>())
            .ToHashSet(StringComparer.Ordinal);
        bool IsExternalInput(string path) => definitionKeys.Contains(path) || stagedSources.Contains(path);
        var inputs = (contract["SharedInputs"] as JsonArray ?? [])
            .Select(item => item!.GetValue<string>())
            .ToHashSet(StringComparer.Ordinal);

        var projects = new JsonObject();
        foreach (var path in selectedProjects)
        {
            if (sourceProjects[path] is not JsonObject sourceProject ||
                !(path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
                    grouped && path.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase)) ||
                sourceProject["Configurations"] is not JsonArray configurations ||
                configurations.Count == 0 || (!grouped && configurations.Count != 1) ||
                !definitionKeys.Contains(path))
            {
                throw new InvalidDataException("Expected one synchronized project configuration: " + path);
            }

            var project = (JsonObject)sourceProject.DeepClone();
            var external = externalProjects[path] as JsonObject;
            if (external is not null)
            {
                var projInputs = (project["Inputs"] as JsonArray ?? [])
                    .Select(item => item!.GetValue<string>())
                    .Where(IsExternalInput)
                    .Select(value => (JsonNode)JsonValue.Create(value)!)
                    .ToArray();
                project["Inputs"] = new JsonArray(projInputs);
            }

            foreach (var item in project["Inputs"] as JsonArray ?? [])
            {
                inputs.Add(item!.GetValue<string>());
            }
            foreach (var configuration in project["Configurations"]!.AsArray().Cast<JsonObject>())
            {
                var framework = configuration["Properties"]?["TargetFramework"]?.GetValue<string>();
                // SDK outer builds coordinate the inner nodes and own no products.
                var outer = grouped && configurations.Count > 1 && framework == "" && !NonEmptyArray(configuration, "OutputDirectories");
                if ((!outer && configuration["ReferenceBoundary"]?.GetValue<bool>() != true) ||
                    NonEmptyArray(configuration, "ImplementationDependencies") ||
                    NonEmptyArray(configuration, "OutputFiles") ||
                    NonEmptyArray(configuration, "CompileGlobs") ||
                    NonEmptyArray(sourceProject, "CompileGlobs"))
                {
                    throw new InvalidDataException("Project requires a standard reference boundary: " + path);
                }
                if (external is not null)
                {
                    var cfgInputs = (configuration["Inputs"] as JsonArray ?? [])
                        .Select(item => item!.GetValue<string>()).Where(IsExternalInput);
                    if (!outer)
                    {
                        var binding = framework is null || external["Framework"]?.GetValue<string>() == framework ? external :
                            (external["AdditionalFrameworks"] as JsonArray ?? []).Cast<JsonObject>()
                                .SingleOrDefault(candidate => candidate["Framework"]?.GetValue<string>() == framework)
                            ?? throw new InvalidDataException($"Missing external project configuration: {path} ({framework})");
                        cfgInputs = cfgInputs.Concat(ExternalInputs(binding));
                    }
                    configuration["Inputs"] = new JsonArray(cfgInputs.Select(value => (JsonNode)JsonValue.Create(value)!).ToArray());
                }
                foreach (var item in configuration["Inputs"] as JsonArray ?? [])
                {
                    inputs.Add(item!.GetValue<string>());
                }
            }

            projects[path] = project;
        }

        if (entries.Length == 0 ||
            entries.Any(path => !projects.ContainsKey(path) || externalProjects.ContainsKey(path)) ||
            externalProjects.Any(pair => !projects.ContainsKey(pair.Key)))
        {
            throw new InvalidDataException("Project selection requires owned entries and reachable external projects");
        }

        var result = new JsonObject();
        foreach (var (key, value) in contract)
        {
            if (key is "Entry" or "Entries" or "Projects" or "DefinitionDigests" or "ExternalProjects" ||
                (key == "PartitionReferences" && value is JsonObject))
            {
                continue;
            }
            result[key] = value?.DeepClone();
        }
        result["Entry"] = entries[0];
        result["Entries"] = new JsonArray(entries.Select(value => (JsonNode)JsonValue.Create(value)!).ToArray());
        result["Projects"] = projects;

        var filteredDefinitions = new JsonObject();
        foreach (var (key, value) in definitions)
        {
            if (inputs.Contains(key))
            {
                filteredDefinitions[key] = value?.DeepClone();
            }
        }
        result["DefinitionDigests"] = filteredDefinitions;

        if (contract["PartitionReferences"] is JsonObject partitionReferences)
        {
            var filteredRefs = new JsonObject();
            foreach (var (key, value) in partitionReferences)
            {
                if (projects.ContainsKey(key))
                {
                    filteredRefs[key] = value?.DeepClone();
                }
            }
            result["PartitionReferences"] = filteredRefs;
        }

        result["ExternalProjects"] = externalProjects.DeepClone();
        return result;
    }
}
