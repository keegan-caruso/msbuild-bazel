using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RulesMSBuild.SourceTools;

internal static class RuntimeSync
{
    private const string ConfigName = "NuGet.config";

    private record Product(string Version, string Recipe, string Common, string Outputs, JsonElement Packages);

    private sealed record ArchiveRequest(string Archive, string Revision, string Version, string Recipe, string Common, string Outputs,
        Dictionary<string, string> Overlay, JsonElement Packages,
        string[] RestoreRoot, string[] BuildRoot, Dictionary<string, string> Trees,
        Dictionary<string, string> RootFiles, string Inventory, string Config) : Product(Version, Recipe, Common, Outputs, Packages);

    private sealed record QualificationRequest(string Version, string Recipe, string Common, string Outputs, JsonElement Packages,
        string Contract, Dictionary<string, string> Trees, Dictionary<string, string> RootFiles, string Inventory, string Config)
        : Product(Version, Recipe, Common, Outputs, Packages);

    private sealed record Evaluation(JsonObject Contract, Dictionary<string, string[]> ProjectOutputs, JsonElement Projects);

    internal static void Project(string[] args)
    {
        var request = ReadRequest<ArchiveRequest>(args[3]);
        if (request.RootFiles is null || request.Inventory is null || request.Config is null ||
            !request.Overlay.ContainsKey(ConfigName))
        {
            throw new InvalidDataException("Runtime source projection requires root file, offline Restore config and inventory outputs");
        }
        using var scratch = new NativeScratch();
        var source = RuntimeProjection.ExtractArchive(request.Archive, request.Revision, scratch.Root);
        foreach (var (relative, file) in request.Overlay)
        {
            RuntimeProjection.CopyFileBytes(file, Staging.Under(source, relative), overwrite: true);
        }

        var (projection, projects) = Evaluate(args, request, scratch.Root, source);
        projection.Stage(source, request.RestoreRoot, request.BuildRoot, request.Trees, request.RootFiles);
        // Preserve the authored config's name when Sync replaces its contents with the offline config.
        RuntimeProjection.CopyFileBytes(Path.Combine(source, ConfigName), request.Config);
        File.WriteAllText(request.Inventory, RuntimeProjectionInventory.Describe(request.Version, projects, projection));
    }

    internal static void Qualify(string[] args)
    {
        var request = ReadRequest<QualificationRequest>(args[3]);
        using var scratch = new NativeScratch();
        var source = Path.Combine(scratch.Root, "source");
        var expected = File.ReadAllText(request.Inventory);
        var staged = RuntimeProjection.MaterializeBuild(
            source, request.Trees, request.RootFiles, ConfigName, request.Config);
        // The runtime's Arcade imports and custom builds require full qualification.
        var (qualified, _) = Evaluate(args, request, scratch.Root, source, (projection, projects) =>
        {
            if (!staged.SetEquals(projection.Build) ||
                RuntimeProjectionInventory.Describe(request.Version, projects, projection) != expected)
            {
                throw new InvalidDataException("Projected runtime inputs or configured graph differ from the source projection inventory");
            }
        });
        File.WriteAllText(request.Contract, qualified.Contract.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    private static T ReadRequest<T>(string path) where T : Product =>
        JsonSerializer.Deserialize<T>(File.ReadAllText(path)) ?? throw new InvalidDataException("Missing runtime request");

    private static (RuntimeProjection Projection, JsonElement Projects) Evaluate(string[] args, Product product,
        string scratch, string source, Action<RuntimeProjection, JsonElement>? verify = null)
    {
        var mapping = Path.Combine(scratch, "sync-mappings.json");
        var entries = RuntimeMappings.Write(product.Recipe, product.Outputs, mapping, product.Common);
        var outputs = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(product.Outputs))!;
        var request = Path.Combine(scratch, "evaluation.json");
        var result = Path.Combine(scratch, "result.json");
        File.WriteAllText(request, JsonSerializer.Serialize(new
        {
            Workspace = source,
            Entries = entries,
            Mappings = mapping,
            PackageLock = ":packages",
            product.Packages,
        }));

        var start = new ProcessStartInfo(args[0], [args[1], "evaluate-contract", args[2], request, result]);
        RunEvaluator(start, result + ".preview", verify is null ? null : file =>
        {
            var preview = Read(file);
            verify(preview.Projection, preview.Projects);
        });
        return Read(result);

        (RuntimeProjection Projection, JsonElement Projects) Read(string file)
        {
            using var input = File.OpenRead(file);
            var evaluation = JsonSerializer.Deserialize<Evaluation>(input) ?? throw new InvalidDataException("Missing contract evaluation");
            foreach (var (key, expected) in outputs)
            {
                if (!evaluation.ProjectOutputs.TryGetValue(key, out var value) || !value.SequenceEqual(expected))
                {
                    throw new InvalidDataException("Standalone runtime producer changed: " + key);
                }
            }
            var projection = RuntimeProjection.Create(source, product.Version, evaluation.Contract);
            projection.ValidateScope();
            return (projection, evaluation.Projects);
        }
    }

    private static void RunEvaluator(ProcessStartInfo start, string preview, Action<string>? verify)
    {
        if (verify is not null)
        {
            start.ArgumentList.Add("--qualify");
            start.RedirectStandardInput = true;
            start.RedirectStandardOutput = true;
        }
        using var process = Process.Start(start) ?? throw new IOException("Cannot start contract evaluation");
        var approved = false;
        try
        {
            if (verify is not null)
            {
                while (process.StandardOutput.ReadLine() is { } line)
                {
                    if (!approved && line == "contract-ready " + preview)
                    {
                        verify(preview);
                        process.StandardInput.WriteLine("qualify");
                        process.StandardInput.Close();
                        approved = true;
                    }
                    else
                    {
                        Console.WriteLine(line);
                    }
                }
            }
        }
        finally
        {
            // On rejection, send EOF and let the evaluator dispose its private workspace.
            if (verify is not null && !approved)
            {
                process.StandardInput.Close();
            }
            process.WaitForExit();
        }
        if (process.ExitCode != 0)
        {
            throw new InvalidDataException($"Contract evaluation exited with {process.ExitCode}");
        }
        if (verify is not null && !approved)
        {
            throw new InvalidDataException("Missing contract preview before qualification");
        }
    }
}
