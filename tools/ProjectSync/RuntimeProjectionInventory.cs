using System.Security.Cryptography;
using System.Text.Json;

namespace RulesMSBuild.ProjectSync;

internal static class RuntimeProjectionInventory
{
    internal static string Describe(string version, EvaluatedGraph evaluated, AnalyzedGraph analyzed, RuntimeProjection projection)
    {
        var contract = projection.Contract;
        var nodes = evaluated.Graph.ProjectNodes.ToDictionary(node => node, node =>
        {
            var project = node.ProjectInstance;
            var path = evaluated.Relative(project.FullPath);
            var configuration = contract.Projects[path].Configurations!.Single(config => config.Properties.All(property =>
                property.Value == (project.GlobalProperties.TryGetValue(property.Key, out var value) ? value : "")));
            var id = ConfiguredProjectKey.Create(path, configuration.Properties);
            var handling = !GraphProjectKind.HasAssembly(project) ? "Dispatch" :
                project.GetPropertyValue("Language") != "C#" || !evaluated.IsStandardNetSdk(node) ||
                    !evaluated.HasReviewedReferenceDocuments(node) || analyzed.ImplementationDependencies[node].Length != 0
                    ? "CustomBuild" :
                analyzed.CanUseReferenceBoundary(node) && project.GetPropertyValue("TargetRefPath").Length != 0
                    ? "InferenceCandidate" : "Qualification";
            return (Id: id, Handling: handling, Configuration: configuration);
        });

        var projects = nodes.OrderBy(pair => pair.Value.Id, StringComparer.Ordinal).Select(pair =>
        {
            var (id, handling, configuration) = pair.Value;
            return new
            {
                Id = id,
                Handling = handling,
                References = pair.Key.ProjectReferences.Select(node => nodes[node].Id).Order(StringComparer.Ordinal),
                configuration.Inputs,
                configuration.OutputFiles,
                configuration.OutputDirectories,
                configuration.PackOutputFiles,
                configuration.PublishDirectory,
                configuration.ImplementationDependencies,
                configuration.ReferenceBoundary,
                configuration.CompilerReference,
            };
        }).ToArray();
        // The runtime shares Arcade imports, multitargeting, generated content
        // and implementation dependencies. Per-node eligibility does not make
        // the product a supported inference group.
        var inventory = JsonSerializer.SerializeToUtf8Bytes(new
        {
            projection.Restore,
            projection.Build,
            contract.SharedInputs,
            DefinitionDigests = Ordered(contract.DefinitionDigests!),
            contract.PackageDigests,
            contract.SdkVersion,
            contract.Entries,
            EntryProperties = Ordered((contract.EntryProperties ?? []).ToDictionary(
                entry => entry.Key, entry => Ordered(entry.Value), StringComparer.Ordinal)),
            Properties = Ordered(contract.Properties),
            contract.TemporaryDirectories,
            RestoreOutputs = contract.Restore!.Outputs,
            Projects = projects,
        });
        return JsonSerializer.Serialize(new
        {
            Version = version,
            Qualification = "FullBuild",
            ScopeDigest = Convert.ToHexStringLower(SHA256.HashData(inventory)),
            Projects = projects.Select(project => new { project.Id, project.Handling }),
        }) + "\n";
    }

    private static IOrderedEnumerable<KeyValuePair<string, T>> Ordered<T>(IReadOnlyDictionary<string, T> values) =>
        values.OrderBy(entry => entry.Key, StringComparer.Ordinal);
}
