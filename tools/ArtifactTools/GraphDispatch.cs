using System.CommandLine;
using System.Diagnostics;

namespace RulesMSBuild.ArtifactTools;

internal sealed record BootstrapRequest(string Dotnet, string Project, string Output, bool PrivateHome, bool PathMap, bool Reuse, string? Packages);
internal sealed record GraphInput(string Source, string Destination);
internal sealed record GraphRequest(string Dotnet, string Runner, string Output, string Contract, string Target,
    string? Sandbox, bool Prepare, string? Prepared, bool Profile, bool Retain, string? Plan,
    GraphInput[] Inputs, string? PartitionRestore, bool SingleNode, bool ScopedRestore);

internal static class GraphDispatch
{
    internal static void AddCommands(RootCommand root)
    {
        var install = CliHost.CreateCommand("install", "Copy a native launcher binary to an output path.");
        var binary = new Argument<string>("binary");
        var installDest = new Argument<string>("destination");
        install.Add(binary);
        install.Add(installDest);
        install.SetAction(parseResult => Install(parseResult.GetRequiredValue(binary), parseResult.GetRequiredValue(installDest)));
        root.Add(install);

        var graph = CliHost.CreateCommand("graph", "Stage inputs and execute a graph action.");
        var graphRequest = new Argument<string>("request");
        graph.Add(graphRequest);
        graph.SetAction(result => Graph(Program.Read(result.GetRequiredValue(graphRequest), ArtifactJson.Default.GraphRequest)));
        root.Add(graph);

        var bootstrap = CliHost.CreateCommand("bootstrap", "Build a managed tool project against a local feed.");
        var bootstrapRequest = new Argument<string>("request");
        bootstrap.Add(bootstrapRequest);
        bootstrap.SetAction(result => Bootstrap(Program.Read(result.GetRequiredValue(bootstrapRequest), ArtifactJson.Default.BootstrapRequest)));
        root.Add(bootstrap);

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

        var copy = CliHost.CreateCommand("copy", "Copy a project output directory after checking its entry assembly.");
        var source = new Argument<string>("source");
        var copyOutput = new Argument<string>("output");
        var assembly = new Argument<string>("assembly");
        copy.Add(source);
        copy.Add(copyOutput);
        copy.Add(assembly);
        copy.SetAction(parseResult => Staging.CopyProject(
            parseResult.GetRequiredValue(source),
            parseResult.GetRequiredValue(copyOutput),
            parseResult.GetRequiredValue(assembly)));
        root.Add(copy);

        var stagePackages = CliHost.CreateCommand("stage-packages", "Stage read-only prepared restore packages.");
        var stageSource = new Argument<string>("source");
        var stageTarget = new Argument<string>("staging");
        stagePackages.Add(stageSource);
        stagePackages.Add(stageTarget);
        stagePackages.SetAction(parseResult =>
        {
            PreparedPackageStaging.StagePackages(parseResult.GetRequiredValue(stageSource), parseResult.GetRequiredValue(stageTarget));
            return 0;
        });
        root.Add(stagePackages);
    }

    internal static int Install(string binary, string destination)
    {
        File.Copy(binary, destination);
        return 0;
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

    private static int Bootstrap(BootstrapRequest request)
    {
        var project = Path.GetFullPath(request.Project);
        var output = Path.GetFullPath(request.Output);
        using var directory = Scratch.ForAction(output, ".bootstrap");
        var scratch = directory.Root;
        var start = Dotnet(request.Dotnet, scratch);
        if (request.PrivateHome)
        {
            start.Environment["HOME"] = start.Environment["TMPDIR"] = scratch;
        }
        var feed = request.Packages is null ? Directory.CreateDirectory(Path.Combine(scratch, "empty")).FullName : Path.GetFullPath(request.Packages);
        var config = Path.Combine(scratch, "NuGet.Config");
        File.WriteAllText(config, MSBuildPolicy.OfflineNuGetConfigXml);
        var args = start.ArgumentList;
        foreach (var arg in new[] { "build", project, "-c", "Release", "-o", output, "--nologo",
            $"-p:BaseIntermediateOutputPath={scratch}/obj/", "-p:Deterministic=true", "-p:UseSharedCompilation=false",
            $"-p:RestoreSources={feed}", $"-p:RestoreConfigFile={config}", "-p:NuGetAudit=false" })
        {
            args.Add(arg);
        }
        if (request.PathMap)
        {
            var repository = Directory.GetParent(project)!.Parent!.Parent!.FullName;
            args.Add($"-p:PathMap={scratch}=/_/bootstrap%2C{repository}=/_/rules_msbuild");
        }
        else
        {
            start.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
            start.Environment["NUGET_PACKAGES"] = Path.Combine(scratch, "packages");
            start.WorkingDirectory = scratch;
            args.Add("-p:DebugType=None");
        }
        if (request.Reuse)
        {
            args.Add("-p:UseAppHost=false");
            args.Add("-p:RulesMSBuildCopyEngine=false");
        }
        return ProcessRunner.Run(start, "Could not start the SDK");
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
        using var scratch = new Scratch();
        var output = Path.GetFullPath(request.Output);
        var retain = request.Retain ? "1" : "0";
        var plan = request.Plan is null ? "-" : Path.GetFullPath(request.Plan);
        // Publication moves products on the same volume after MSBuild releases its workspace.
        using var staging = !request.Prepare && target != "DesignTimeBuild" && restore != "create" ? Scratch.ForAction(output, ".stage") : null;
        var root = restore == "create" ? Path.Combine(scratch.Root, "restore") : staging?.Root ?? output;
        var workspace = Directory.CreateDirectory(Path.Combine(root, "workspace")).FullName;
        foreach (var input in request.Inputs)
        {
            Staging.Input(input.Source, workspace, input.Destination);
        }
        if (request.Sandbox is { } sandbox)
        {
            var bwrap = new ProcessStartInfo("/usr/bin/env");
            var dotnetRoot = Path.GetDirectoryName(Path.GetFullPath(dotnet))!;
            bwrap.Environment["DOTNET_ROOT"] = dotnetRoot;
            bwrap.Environment["DOTNET_CLI_HOME"] = scratch.Root;
            bwrap.Environment["HOME"] = scratch.Root;
            bwrap.Environment["PATH"] = dotnetRoot + ":/usr/bin:/bin";
            IsolatedDotnet.Apply(bwrap.Environment);
            if (request.SingleNode)
            {
                bwrap.Environment["TMPDIR"] = scratch.Root;
            }
            var preparedPath = request.Prepared is null ? null : Path.GetFullPath(request.Prepared);
            if (preparedPath is not null && OperatingSystem.IsLinux())
            {
                var manifestLeaf = Path.Combine(preparedPath, "prepared", "manifest.json");
                if (File.Exists(manifestLeaf))
                {
                    var preparedDir = Path.GetDirectoryName(PathResolution.RealPath(manifestLeaf))!;
                    if (Directory.Exists(Path.Combine(preparedDir, ".nuget")))
                    {
                        PreparedPackageStaging.StagePackages(preparedDir, Path.Combine(scratch.Root, "staged"));
                        bwrap.Environment["RULES_MSBUILD_PACKAGES_STAGED"] = "1";
                    }
                }
            }
            bwrap.ArgumentList.Add("bash");
            bwrap.ArgumentList.Add(Path.GetFullPath(sandbox));
            bwrap.Environment["GRAPH_SDK"] = dotnetRoot;
            bwrap.Environment["GRAPH_RUNNER"] = runner;
            bwrap.Environment["GRAPH_OUTPUT"] = root;
            bwrap.Environment["GRAPH_CONTRACT"] = manifest;
            bwrap.Environment["GRAPH_SCRATCH"] = scratch.Root;
            bwrap.Environment["GRAPH_TARGET"] = target;
            bwrap.Environment["GRAPH_MODE"] = request.Prepare ? "prepare" : "action";
            bwrap.Environment["GRAPH_PREPARED"] = preparedPath;
            bwrap.Environment["GRAPH_PROFILE"] = request.Profile ? "1" : "0";
            bwrap.Environment["RULES_MSBUILD_GRAPH_SINGLE_NODE"] = request.SingleNode ? "1" : null;
            var code = ProcessRunner.Run(bwrap, "Could not start the SDK");
            if (code != 0)
            {
                return code;
            }
            if (request.Prepare)
            {
                if (Directory.Exists(workspace))
                {
                    Directory.Delete(workspace, recursive: true);
                }
                var report = Path.Combine(root, "report.json");
                if (File.Exists(report))
                {
                    File.Delete(report);
                }
                return 0;
            }
            if (staging != null)
            {
                var publish = Dotnet(dotnet, scratch.Root);
                publish.Environment["HOME"] = scratch.Root;
                publish.Environment["PATH"] = publish.Environment["DOTNET_ROOT"] + ":/usr/bin:/bin";
                foreach (var arg in new[]
                {
                    "exec", Path.Combine(runner, "GraphBuild.dll"), "publish",
                    manifest, staging.Root, output, target, retain,
                    plan
                })
                {
                    publish.ArgumentList.Add(arg);
                }
                return ProcessRunner.Run(publish, "Could not start the SDK");
            }
            return 0;
        }
        var start = Dotnet(dotnet, scratch.Root);
        var env = start.Environment;
        env["HOME"] = scratch.Root;
        env["PATH"] = env["DOTNET_ROOT"] + Path.PathSeparator + (OperatingSystem.IsWindows() ? Environment.SystemDirectory : "/usr/bin:/bin");
        env["RULES_MSBUILD_SCOPED_RESTORE"] = request.ScopedRestore ? "1" : null;
        env["RULES_MSBUILD_GRAPH_SINGLE_NODE"] = request.SingleNode ? "1" : null;
        if (request.SingleNode)
        {
            env["TMPDIR"] = scratch.Root;
        }
        if (request.Profile)
        {
            env["RULES_MSBUILD_GRAPH_PROFILE"] = "1";
        }
        if (restore == "apply")
        {
            env["RULES_MSBUILD_PARTITION_ASSETS"] = Path.GetFullPath(request.Prepared!);
        }
        var create = restore == "create";
        foreach (var arg in new[] { "exec", Path.Combine(runner, "GraphBuild.dll"),
            create ? "partition-restore" : "action", workspace, manifest,
            Path.Combine(create ? scratch.Root : root, "report.json"), create ? output : target })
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
