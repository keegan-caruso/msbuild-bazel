using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;

namespace RulesMSBuild.ProjectSync;

// Analysis knows the runtime product and tree roots. Only ProjectSync knows
// the files required inside each tree after evaluating the locked projects.
internal static class RuntimeSync
{
    private sealed record Request(string Archive, string Revision, string Version, string Recipe, string Common, string Outputs,
        Dictionary<string, string> Overlay, SyncPackage[] Packages, string Contract,
        string[] RestoreRoot, string[] BuildRoot, Dictionary<string, string> Trees);

    internal static void Run(string sdk, string requestFile)
    {
        var request = JsonSerializer.Deserialize<Request>(File.ReadAllText(requestFile)) ?? throw new InvalidDataException("Missing runtime request");
        var scratch = Directory.CreateTempSubdirectory("runtime-sync-");
        try
        {
            using var environment = new EnvironmentScope();
            var dotnet = Path.GetDirectoryName(Path.GetDirectoryName(sdk))!;
            environment.Set("DOTNET_ROOT", dotnet);
            environment.Set("PATH", dotnet + ":/usr/bin:/bin");
            environment.ApplyProfile(Path.Combine(scratch.FullName, "home"));
            var source = Path.Combine(scratch.FullName, WorkspaceView.Safe("runtime-" + request.Revision));
            using (SyncProfile.Measure("runtime-archive-materialization"))
            {
                using var input = new GZipStream(File.OpenRead(request.Archive), CompressionMode.Decompress);
                TarFile.ExtractToDirectory(input, scratch.FullName, false);
                foreach (var (relative, file) in request.Overlay)
                {
                    SyncFiles.Copy(file, Path.Combine(source, WorkspaceView.Safe(relative)), overwrite: true);
                }
            }

            // Keep the original source pristine. Qualification writes Restore
            // assets and compiles in the private copy owned by WorkspaceView.
            var mapping = Path.Combine(scratch.FullName, "sync-mappings.json");
            var entries = SyncProfile.Run("runtime-entry-discovery", () => RuntimeMappings.Write(request.Recipe, request.Outputs, mapping, request.Common));
            var outputs = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(request.Outputs))!;
            using var view = SyncProfile.Run("producer-bindings", () => WorkspaceView.CreateBound(source,
                new SyncInputs([], request.Packages, ":packages"), new Runfiles("."), WorkspaceStagingMode.PackageCopy));
            GraphGenerator.Evaluate(new SyncOptions(view.Root, sdk, entries, false, source, View: view,
                PackageBuild: true, Mappings: new GraphMappings(mapping), ResolveReferences: true),
                (evaluated, _, contract, _) =>
                {
                    var actual = GraphStarlarkEmitter.CollectRuntimeOutputs(evaluated);
                    foreach (var (key, expected) in outputs)
                    {
                        if (!actual.TryGetValue(key, out var value) || !value.SequenceEqual(expected))
                        {
                            throw new InvalidDataException("Standalone runtime producer changed: " + key);
                        }
                    }
                    Project(source, request, contract);
                });
        }
        finally
        {
            scratch.Delete(true);
        }
    }

    private static void Project(string source, Request request, GraphContract contract)
    {
        if (contract.SdkVersion != "11.0.100" || contract.Properties["TargetArchitecture"] != "arm64" ||
            contract.Properties["TargetOS"] != "linux" || contract.Restore is not { } restore)
        {
            throw new InvalidDataException("Expected a prepared Linux ARM64 runtime graph with SDK 11.0.100");
        }
        var inputs = contract.Projects.Values.SelectMany(project => project.Inputs.Concat(
            (project.Configurations ?? []).SelectMany(configuration => configuration.Inputs))).ToHashSet(StringComparer.Ordinal);
        inputs.UnionWith(contract.SharedInputs);
        if (request.Version == "11.0.0")
        {
            // XliffTasks and ApiCompat read these after compilation in .NET 11.
            var extra = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var project in contract.Projects.Keys)
            {
                var directory = Path.GetDirectoryName(WorkspaceView.Safe(project))!;
                var suppression = directory + "/CompatibilitySuppressions.xml";
                if (File.Exists(Path.Combine(source, suppression)))
                {
                    extra.Add(suppression);
                }
                var resources = Path.Combine(source, directory, "Resources/xlf");
                if (Directory.Exists(resources))
                {
                    extra.UnionWith(Directory.EnumerateFiles(resources, "*.xlf").Select(file => Path.GetRelativePath(source, file)));
                }
            }
            extra.ExceptWith(inputs);
            if (extra.Count != 22)
            {
                throw new InvalidDataException("Recheck pinned source translations and compatibility suppressions");
            }
            string[] Include(string[] paths) => paths.Union(extra).Order(StringComparer.Ordinal).ToArray();
            restore = restore with
            {
                Inputs = Include(restore.Inputs)
            };
            contract = contract with
            {
                SharedInputs = Include(contract.SharedInputs),
                Restore = restore
            };
        }
        inputs.UnionWith(restore.Inputs);
        using (SyncProfile.Measure("runtime-input-materialization"))
        {
            Stage("restore", restore.Inputs, request.RestoreRoot);
            Stage("build", inputs, request.BuildRoot);
        }
        string content;
        using (SyncProfile.Measure("contract-serialization"))
        {
            content = JsonSerializer.Serialize(contract, new JsonSerializerOptions { WriteIndented = true }) + "\n";
        }
        using (SyncProfile.Measure("contract-publication"))
        {
            File.WriteAllText(request.Contract, content);
        }

        void Stage(string stage, IEnumerable<string> paths, string[] roots)
        {
            var files = paths.ToHashSet(StringComparer.Ordinal);
            if (!files.Where(path => !path.Contains('/')).ToHashSet(StringComparer.Ordinal).SetEquals(roots))
            {
                throw new InvalidDataException("Runtime root inputs changed for " + stage);
            }
            foreach (var path in files.Except(roots))
            {
                var parts = WorkspaceView.Safe(path).Split('/', 2);
                var target = request.Trees[stage + "/" + parts[0]];
                SyncFiles.Copy(Path.Combine(source, path), Path.Combine(target, parts[1]));
            }
        }
    }
}
