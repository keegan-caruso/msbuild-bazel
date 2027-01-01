using System.CommandLine;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.NET.HostModel.AppHost;

namespace RulesMSBuild.ArtifactTools;

internal sealed record GraphInput(string Source, string Destination);
internal sealed record GraphRequest(string Dotnet, string Runner, string Output, string Contract, string Target,
    bool Prepare, string? Prepared, bool Retain, string? Plan,
    GraphInput[] Inputs, string? PartitionRestore, bool SingleNode, bool ScopedRestore, string[]? Args = null);

internal static class GraphDispatch
{
    internal static void AddCommands(RootCommand root)
    {
        var launcher = CliHost.CreateCommand("windows-launcher", "Bind the target SDK apphost to the Bazel-built launcher runtime.");
        var template = new Argument<string>("template");
        var destination = new Argument<string>("destination");
        var support = new Argument<string>("support");
        launcher.Add(template);
        launcher.Add(destination);
        launcher.Add(support);
        launcher.SetAction(result => WindowsLauncher(result.GetRequiredValue(template), result.GetRequiredValue(destination), result.GetRequiredValue(support)));
        root.Add(launcher);

        var graph = CliHost.CreateCommand("graph", "Stage inputs and execute a graph action.");
        var graphRequest = new Argument<string>("request");
        graph.Add(graphRequest);
        graph.SetAction(result => Graph(Program.Read(result.GetRequiredValue(graphRequest), ArtifactJson.Default.GraphRequest)));
        root.Add(graph);

        var metadata = CliHost.CreateCommand("metadata", "Validate and copy read-only runfiles metadata.", passthrough: true);
        var tree = new Argument<string>("tree");
        var index = new Argument<string>("index");
        var expected = new Argument<string>("expected");
        var entry = new Argument<string>("entry");
        var metadataOutput = new Argument<string>("output");
        metadata.Add(tree);
        metadata.Add(index);
        metadata.Add(expected);
        metadata.Add(entry);
        metadata.Add(metadataOutput);
        metadata.SetAction(parseResult => Staging.Metadata(
            parseResult.GetRequiredValue(tree),
            parseResult.GetRequiredValue(index),
            parseResult.GetRequiredValue(expected),
            parseResult.GetRequiredValue(entry),
            parseResult.GetRequiredValue(metadataOutput),
            parseResult.UnmatchedTokens.ToArray()));
        root.Add(metadata);

        var runtime = CliHost.CreateCommand("runtime", "Copy SDK runtime files listed in a manifest.");
        var runtimeManifest = new Argument<string>("manifest");
        runtime.Add(runtimeManifest);
        runtime.SetAction(parseResult =>
        {
            var path = parseResult.GetRequiredValue(runtimeManifest);
            return Staging.Runtime(path.StartsWith('@') ? path[1..] : path);
        });
        root.Add(runtime);
    }

    private static void WindowsLauncher(string template, string destination, string support)
    {
        // The worker can be Unix. Always embed paths relative to the Windows PE
        // and search only the SDK runtime in the declared Bazel output tree.
        var root = Path.GetRelativePath(Path.GetDirectoryName(Path.GetFullPath(destination))!, support).Replace('/', '\\');
        HostWriter.CreateAppHost(template, destination, root + @"\ArtifactTools.dll",
            dotNetSearchOptions: new HostWriter.DotNetSearchOptions
            {
                Location = HostWriter.DotNetSearchOptions.SearchLocation.AppRelative,
                // The apphost resolves this from the managed DLL directory.
                AppRelativeDotNet = ".",
            });
    }

    internal static ProcessStartInfo Dotnet(string executable, string scratch)
    {
        var start = new ProcessStartInfo(Path.GetFullPath(executable));
        var env = start.Environment;
        env["DOTNET_ROOT"] = Path.GetDirectoryName(start.FileName);
        env["DOTNET_CLI_HOME"] = scratch;
        IsolatedDotnet.Apply(env);
        IsolatedDotnet.ApplyWindowsProfile(env, scratch, OperatingSystem.IsWindows());
        return start;
    }

    private static int Graph(GraphRequest request)
    {
        var dotnet = request.Dotnet;
        var runner = Path.GetFullPath(request.Runner);
        var manifest = Path.GetFullPath(request.Contract);
        var target = request.Target;
        var restore = request.PartitionRestore;
        if (restore is not (null or "apply" or "create"))
        {
            throw new ArgumentException("Unknown partition Restore mode");
        }
        if (restore == "apply" && request.Prepared is null)
        {
            throw new ArgumentException("Partition Restore apply requires prepared assets");
        }
        if (request.Prepare && request.Prepared is not null || (restore == "create" && !request.Prepare))
        {
            throw new ArgumentException("Inconsistent Restore request");
        }
        using var scratch = new Scratch();
        var output = Path.GetFullPath(request.Output);
        var retain = request.Retain ? "1" : "0";
        var plan = request.Plan is null ? "-" : Path.GetFullPath(request.Plan);
        // Publication moves products on the same volume after MSBuild releases its workspace.
        using var staging = !request.Prepare && target != "DesignTimeBuild" ? Scratch.ForAction(output, ".stage") : null;
        var root = request.Prepare ? Path.Combine(scratch.Root, "restore") : staging?.Root ?? output;
        var workspace = Directory.CreateDirectory(Path.Combine(root, "workspace")).FullName;
        foreach (var input in request.Inputs)
        {
            Staging.Input(input.Source, workspace, input.Destination);
        }
        var start = Dotnet(dotnet, scratch.Root);
        var env = start.Environment;
        env["HOME"] = scratch.Root;
        env["PATH"] = IsolatedDotnet.SearchPath(env["DOTNET_ROOT"]!);
        env["RULES_MSBUILD_SCOPED_RESTORE"] = request.ScopedRestore ? "1" : null;
        env["RULES_MSBUILD_GRAPH_SINGLE_NODE"] = request.SingleNode ? "1" : null;
        env["RULES_MSBUILD_GRAPH_ARGS"] = request.Args is { Length: > 0 } args
            ? JsonSerializer.Serialize(args, ArtifactJson.Default.StringArray) : null;
        if (request.SingleNode)
        {
            env["TMPDIR"] = scratch.Root;
        }
        if (restore == "apply")
        {
            env["RULES_MSBUILD_PARTITION_ASSETS"] = Path.GetFullPath(request.Prepared!);
        }
        else if (request.Prepared is not null)
        {
            env["RULES_MSBUILD_GRAPH_PREPARED_RESTORE"] = Path.GetFullPath(Path.Combine(request.Prepared, "prepared"));
        }
        var mode = restore == "create" ? "partition-restore" : request.Prepare ? "prepare" : "action";
        var destination = restore == "create" ? output : request.Prepare ? Path.Combine(output, "prepared") : target;
        foreach (var arg in new[] { "exec", Path.Combine(runner, "GraphBuild.dll"),
            mode, workspace, manifest, Path.Combine(request.Prepare ? scratch.Root : root, "report.json"), destination })
        {
            start.ArgumentList.Add(arg);
        }
        if (staging != null)
        {
            start.ArgumentList.Add("--publish");
            start.ArgumentList.Add(output);
            start.ArgumentList.Add(retain);
            start.ArgumentList.Add(plan);
        }
        return ProcessRunner.Run(start, "Could not start the SDK");
    }
}
