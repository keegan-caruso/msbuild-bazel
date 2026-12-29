using System.Text.Json;

namespace RulesMSBuild.ProjectSync;

// Analysis knows the runtime product and tree roots. Only ProjectSync knows
// the files required inside each tree after evaluating the locked projects.
internal static class RuntimeSync
{
    private const string ConfigName = "NuGet.config";

    private record Product(string Version, string Recipe, string Common, string Outputs, SyncPackage[] Packages);

    private sealed record ArchiveRequest(string Archive, string Revision, string Version, string Recipe, string Common, string Outputs,
        Dictionary<string, string> Overlay, SyncPackage[] Packages, string Contract,
        string[] RestoreRoot, string[] BuildRoot, Dictionary<string, string> Trees,
        Dictionary<string, string>? RootFiles, string? Inventory, string? Config) : Product(Version, Recipe, Common, Outputs, Packages);

    private sealed record QualificationRequest(string Version, string Recipe, string Common, string Outputs, SyncPackage[] Packages,
        string Contract, Dictionary<string, string> Trees, Dictionary<string, string> RootFiles, string Inventory, string Config)
        : Product(Version, Recipe, Common, Outputs, Packages);

    internal static void Run(string sdk, string requestFile, bool projectOnly = false)
    {
        var request = ReadRequest<ArchiveRequest>(requestFile);
        if (projectOnly && (request.RootFiles is null || request.Inventory is null || request.Config is null ||
            !request.Overlay.ContainsKey(ConfigName)))
        {
            throw new InvalidDataException("Runtime source projection requires root file, offline Restore config and inventory outputs");
        }
        WithWorkspace(sdk, scratch =>
        {
            string source;
            using (SyncProfile.Measure("runtime-archive-materialization"))
            {
                source = RuntimeProjection.ExtractArchive(request.Archive, request.Revision, scratch);
                foreach (var (relative, file) in request.Overlay)
                {
                    SyncFiles.Copy(file, Path.Combine(source, WorkspaceView.Safe(relative)), overwrite: true);
                }
            }

            Evaluate(sdk, request, scratch, source, resolve: !projectOnly, classify: projectOnly,
                (evaluated, analyzed, projection) =>
                {
                    if (projectOnly)
                    {
                        projection.ValidateScope();
                    }
                    projection.Stage(source, request.RestoreRoot, request.BuildRoot, request.Trees, request.RootFiles);
                    if (projectOnly)
                    {
                        // Preserve the authored config's name when WorkspaceView
                        // replaces its contents with the offline config.
                        SyncFiles.Copy(Path.Combine(source, ConfigName), request.Config!);
                        File.WriteAllText(request.Inventory!, RuntimeProjectionInventory.Describe(request.Version, evaluated, analyzed, projection));
                    }
                    else
                    {
                        PublishContract(request.Contract, projection.Contract);
                    }
                });
        });
    }

    internal static void Qualify(string sdk, string requestFile)
    {
        var request = ReadRequest<QualificationRequest>(requestFile);
        WithWorkspace(sdk, scratch =>
        {
            var source = Path.Combine(scratch, "source");
            var expected = File.ReadAllText(request.Inventory);
            var staged = SyncProfile.Run("runtime-projected-materialization", () => RuntimeProjection.MaterializeBuild(
                source, request.Trees, request.RootFiles, ConfigName, request.Config));
            // The runtime's shared Arcade imports and custom builds require
            // full qualification of compiler references and dependency copies.
            Evaluate(sdk, request, scratch, source, resolve: true, classify: true,
                (_, _, projection) => PublishContract(request.Contract, projection.Contract),
                (evaluated, analyzed, projection) =>
                {
                    projection.ValidateScope();
                    if (!staged.SetEquals(projection.Build) ||
                        RuntimeProjectionInventory.Describe(request.Version, evaluated, analyzed, projection) != expected)
                    {
                        throw new InvalidDataException("Projected runtime inputs or configured graph differ from the source projection inventory");
                    }
                });
        });
    }

    private static T ReadRequest<T>(string path) where T : Product =>
        JsonSerializer.Deserialize<T>(File.ReadAllText(path)) ?? throw new InvalidDataException("Missing runtime request");

    private static void WithWorkspace(string sdk, Action<string> use)
    {
        var scratch = Directory.CreateTempSubdirectory("runtime-sync-");
        try
        {
            using var environment = new EnvironmentScope();
            var dotnet = Path.GetDirectoryName(Path.GetDirectoryName(sdk))!;
            environment.Set("DOTNET_ROOT", dotnet);
            environment.Set("PATH", dotnet + ":/usr/bin:/bin");
            environment.ApplyProfile(Path.Combine(scratch.FullName, "home"));
            use(scratch.FullName);
        }
        finally
        {
            scratch.Delete(true);
        }
    }

    private static void Evaluate(string sdk, Product product, string scratch, string source, bool resolve, bool classify,
        Action<EvaluatedGraph, AnalyzedGraph, RuntimeProjection> use,
        Action<EvaluatedGraph, AnalyzedGraph, RuntimeProjection>? verify = null)
    {
        // Keep the source pristine. Restore and compiler qualification use a
        // writable copy owned by WorkspaceView.
        var mapping = Path.Combine(scratch, "sync-mappings.json");
        var entries = SyncProfile.Run("runtime-entry-discovery", () => RuntimeMappings.Write(product.Recipe, product.Outputs, mapping, product.Common));
        var outputs = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(product.Outputs))!;
        using var view = SyncProfile.Run("producer-bindings", () => WorkspaceView.CreateBound(source,
            new SyncInputs([], product.Packages, ":packages"), new Runfiles("."), WorkspaceStagingMode.PackageCopy));
        GraphGenerator.Evaluate(new SyncOptions(view.Root, sdk, entries, false, source, View: view,
            PackageBuild: true, Mappings: new GraphMappings(mapping), ResolveReferences: resolve, ClassifyReferences: classify),
            (evaluated, analyzed, contract, _) => Consume(evaluated, analyzed, contract, use),
            verify is null ? null : (evaluated, analyzed, contract) => Consume(evaluated, analyzed, contract, verify));

        void Consume(EvaluatedGraph evaluated, AnalyzedGraph analyzed, GraphContract contract,
            Action<EvaluatedGraph, AnalyzedGraph, RuntimeProjection> consume)
        {
            var actual = GraphStarlarkEmitter.CollectRuntimeOutputs(evaluated);
            foreach (var (key, expected) in outputs)
            {
                if (!actual.TryGetValue(key, out var value) || !value.SequenceEqual(expected))
                {
                    throw new InvalidDataException("Standalone runtime producer changed: " + key);
                }
            }
            consume(evaluated, analyzed, RuntimeProjection.Create(source, product.Version, contract));
        }
    }

    private static void PublishContract(string output, GraphContract contract)
    {
        string content;
        using (SyncProfile.Measure("contract-serialization"))
        {
            content = JsonSerializer.Serialize(contract, new JsonSerializerOptions { WriteIndented = true }) + "\n";
        }
        using (SyncProfile.Measure("contract-publication"))
        {
            File.WriteAllText(output, content);
        }
    }
}
