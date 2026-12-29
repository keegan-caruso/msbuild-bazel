using System.Collections.Concurrent;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Execution;
using Microsoft.Build.Graph;

namespace RulesMSBuild.GraphBuild;

internal sealed record GraphEvaluationOptions(
    string Root, string SdkRoot, bool Restored = false, RestoredInputs? Prepared = null, string? DebugSourceRoot = null,
    InputLinks? Links = null, IReadOnlyDictionary<string, string>? VerifiedDigests = null, bool CaptureInputDigests = true);

internal static class GraphEvaluator
{
    internal static ProjectGraph Evaluate(GraphContract contract, ContractFiles files, ProjectCollection collection,
        ConcurrentDictionary<ProjectInstance, string[]> imports, string? debugSourceRoot, bool hasLinks)
    {
        var partitionReferenceCache = new PartitionReferenceCache();
        ProjectGraph graph;
        Dictionary<string, string> Properties()
        {
            var sdk = Path.Combine(files.Sdk, "sdk", contract.SdkVersion);
            if (!Directory.Exists(sdk))
            {
                throw new InvalidDataException("Selected SDK is missing: " + contract.SdkVersion);
            }
            var properties = new Dictionary<string, string>(contract.Properties, StringComparer.OrdinalIgnoreCase);
            if (properties.Keys.Any(MSBuildPolicy.IsOwnedBuildProperty))
            {
                throw new InvalidDataException("SDK host paths, PathMap, Deterministic and UseSharedCompilation are controlled by the graph runner");
            }
            if (debugSourceRoot is not null && (!Path.IsPathFullyQualified(debugSourceRoot) || debugSourceRoot.IndexOfAny([',', '=', ';', '\r', '\n']) >= 0))
            {
                throw new InvalidDataException("Debug source root must be an absolute directory without PathMap separators");
            }
            var sourceDestination = debugSourceRoot is null ? "/_/workspace" : Path.TrimEndingDirectorySeparator(debugSourceRoot).Replace('\\', '/');
            properties["PathMap"] = !hasLinks || contract.PackageDigests is { Length: > 0 } ? files.Root + "=" + sourceDestination + "," + files.Sdk + "=/_/sdk" :
                files.Sdk + "=/_/sdk," + files.Root + "=" + sourceDestination;
            properties["UseSharedCompilation"] = "false";
            properties["Deterministic"] = "true";
            properties["NETCoreSdkBundledVersionsProps"] = MSBuildPolicy.BundledVersionsProps(sdk);
            return properties;
        }
        var properties = Properties();
        var evaluationContext = EvaluationContext.Create(EvaluationContext.SharingPolicy.Shared);
        var allocatedBefore = GraphProfile.Enabled ? GC.GetTotalAllocatedBytes(precise: true) : 0;
        using (GraphProfile.Measure("projectEvaluation"))
        {
            GraphSolutions.Validate(files.Root, contract.Entries ?? [contract.Entry], contract.Properties.Keys.Concat((contract.EntryProperties ?? []).Values.SelectMany(values => values.Keys)));
            graph = new ProjectGraph((contract.Entries ?? [contract.Entry]).Select(entry => new ProjectGraphEntryPoint(files.ResolveInput(entry), GraphEntryProperties.For(entry, properties, contract.EntryProperties ?? []))), collection,
                (path, globals, projects) =>
                {
                    var external = contract.ExternalProjects?.ContainsKey(RelativePathComponents.LogicalRelative(files.Root, path)) == true;
                    var options = new ProjectOptions
                    {
                        GlobalProperties = globals,
                        ProjectCollection = projects,
                        // Graph builds do not need IDE-only items from inactive conditions.
                        LoadSettings = ProjectLoadSettings.DoNotEvaluateElementsWithFalseCondition,
                        EvaluationContext = evaluationContext
                    };
                    ProjectInstance instance;
                    using (GraphProfile.Measure(external ? "externalProjectLoad" : contract.ExternalProjects is not null ? "partitionProjectLoad" : "projectLoad"))
                    {
                        instance = ProjectInstance.FromFile(path, options);
                        AnalyzerConfigs.Bound(instance, files.Root, files.Sdk);
                    }
                    var imported = instance.ImportPaths;
                    if (contract.OwnedOnly)
                    {
                        PartitionBinding.Bind(instance, contract, files, partitionReferenceCache);
                    }
                    if (external)
                    {
                        // Keep the SDK ProjectReference protocol without invoking CoreBuild.
                        instance.SetProperty("BuildDependsOn", "GetTargetPath");
                    }
                    // Transfer targets and task registrations to out-of-process nodes.
                    instance.TranslateEntireState = true;
                    using (GraphProfile.Measure("importCapture"))
                    {
                        imports[instance] = imported.Distinct().ToArray();
                    }
                    return instance;
                });
        }
        if (GraphProfile.Enabled)
        {
            GraphProfile.RecordBytes("projectEvaluation", GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore);
        }
        if (debugSourceRoot is not null && graph.ProjectNodes.Any(node => !node.ProjectInstance.GetPropertyValue("Configuration").Equals("Debug", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("Debug source root requires Debug configuration for every graph node");
        }
        return graph;
    }
}
