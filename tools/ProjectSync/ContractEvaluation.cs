using System.Text.Json;

namespace RulesMSBuild.ProjectSync;

// A caller supplies the workspace, mappings and package archives. Keep the
// writable Restore and compiler view, including its MSBuild objects, private.
internal static class ContractEvaluation
{
    private sealed record Request(string Workspace, string[] Entries, string Mappings, SyncInputs Inputs);

    internal static void Run(string sdk, string requestFile, string result, bool qualify)
    {
        var request = JsonSerializer.Deserialize<Request>(File.ReadAllText(requestFile))
            ?? throw new InvalidDataException("Missing contract evaluation request");
        using var environment = new EnvironmentScope();
        var dotnet = Path.GetDirectoryName(Path.GetDirectoryName(sdk))!;
        environment.Set("DOTNET_ROOT", dotnet);
        environment.Set("PATH", IsolatedDotnet.SearchPath(dotnet));
        environment.ApplyProfile(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(requestFile))!, "home"));
        var workspace = WorkspaceView.PhysicalPath(request.Workspace);
        using var view = WorkspaceView.CreateBound(workspace, request.Inputs, new Runfiles("."), WorkspaceStagingMode.PackageCopy);
        GraphGenerator.Evaluate(new SyncOptions(view.Root, sdk, request.Entries, false, workspace, View: view,
            PackageBuild: true, Mappings: new GraphMappings(request.Mappings), ResolveReferences: qualify, ClassifyReferences: true),
            (evaluated, analyzed, contract, _) => WriteResult(result, evaluated, analyzed, contract),
            qualify ? Verify : null);

        // Keep one restored graph alive across the caller's scope check.
        // EOF or a rejected preview must never start the private Build.
        void Verify(EvaluatedGraph evaluated, AnalyzedGraph analyzed, GraphContract contract)
        {
            WriteResult(result + ".preview", evaluated, analyzed, contract);
            Console.WriteLine("contract-ready");
            Console.Out.Flush();
            if (Console.ReadLine() != "qualify")
            {
                throw new InvalidDataException("Contract qualification was not approved");
            }
        }
    }

    private static void WriteResult(string result, EvaluatedGraph evaluated, AnalyzedGraph analyzed, GraphContract contract)
    {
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
        using var output = File.Create(result);
        JsonSerializer.Serialize(output, new
        {
            Contract = contract,
            ProjectOutputs = GraphStarlarkEmitter.CollectRuntimeOutputs(evaluated),
            Projects = projects,
        });
    }
}
