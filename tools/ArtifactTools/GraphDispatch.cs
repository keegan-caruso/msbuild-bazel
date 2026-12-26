using System.CommandLine;
using System.Diagnostics;

namespace RulesMSBuild.ArtifactTools;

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

        var graph = CliHost.CreateCommand("graph", "Stage inputs and execute a graph action.", passthrough: true);
        graph.SetAction(parseResult =>
        {
            var graphArgs = parseResult.UnmatchedTokens.ToArray();
            if (graphArgs is [var manifest] && manifest.StartsWith('@'))
            {
                return Graph(File.ReadAllLines(manifest[1..]));
            }
            return Graph(graphArgs);
        });
        root.Add(graph);

        var bootstrap = CliHost.CreateCommand("bootstrap", "Build a managed tool project against a local feed.");
        var dotnet = new Argument<string>("dotnet");
        var project = new Argument<string>("project");
        var bootstrapOutput = new Argument<string>("output");
        var home = new Argument<string>("home");
        var map = new Argument<string>("map");
        var reuse = new Argument<string>("reuse");
        var feed = new Argument<string>("feed");
        bootstrap.Add(dotnet);
        bootstrap.Add(project);
        bootstrap.Add(bootstrapOutput);
        bootstrap.Add(home);
        bootstrap.Add(map);
        bootstrap.Add(reuse);
        bootstrap.Add(feed);
        bootstrap.SetAction(parseResult => Bootstrap(
            parseResult.GetRequiredValue(dotnet),
            Path.GetFullPath(parseResult.GetRequiredValue(project)),
            Path.GetFullPath(parseResult.GetRequiredValue(bootstrapOutput)),
            parseResult.GetRequiredValue(home) == "1",
            parseResult.GetRequiredValue(map) == "1",
            parseResult.GetRequiredValue(reuse) == "1",
            parseResult.GetRequiredValue(feed)));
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

    internal static int Bootstrap(string dotnet, string project, string output, bool privateHome, bool map, bool reuse, string packages)
    {
        using var directory = new Scratch();
        var scratch = directory.Root;
        var start = Dotnet(dotnet, scratch);
        if (privateHome)
        {
            start.Environment["HOME"] = start.Environment["TMPDIR"] = scratch;
        }
        var feed = packages == "-" ? Directory.CreateDirectory(Path.Combine(scratch, "empty")).FullName : Path.GetFullPath(packages);
        var config = Path.Combine(scratch, "NuGet.Config");
        File.WriteAllText(config, MSBuildPolicy.OfflineNuGetConfigXml);
        var args = start.ArgumentList;
        foreach (var arg in new[] { "build", project, "-c", "Release", "-o", output, "--nologo",
            $"-p:BaseIntermediateOutputPath={scratch}/obj/", "-p:UseSharedCompilation=false",
            $"-p:RestoreSources={feed}", $"-p:RestoreConfigFile={config}", "-p:NuGetAudit=false" })
        {
            args.Add(arg);
        }
        if (map)
        {
            var repository = Directory.GetParent(project)!.Parent!.Parent!.FullName;
            args.Add($"-p:PathMap={repository}=/_/rules_msbuild%2C{scratch}=/_/bootstrap");
        }
        else
        {
            start.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
            start.Environment["NUGET_PACKAGES"] = Path.Combine(scratch, "packages");
            start.WorkingDirectory = scratch;
            args.Add("-p:DebugType=None");
        }
        if (reuse)
        {
            args.Add("-p:UseAppHost=false");
            args.Add("-p:RulesMSBuildCopyEngine=false");
        }
        return ProcessRunner.Run(start, "Could not start the SDK");
    }

    internal static int Graph(string[] args)
    {
        if (args is not [var dotnet, var runner, var destination, var manifest, var target, var isolated, var sandbox, var mode, var prepared, var profile, var retain, var plan, ..]
            || args.Length % 2 != 0 || isolated is not ("0" or "1") || mode is not ("prepare" or "action"))
        {
            throw new ArgumentException("Expected graph action header and source/destination pairs");
        }
        using var scratch = new Scratch();
        var output = Path.GetFullPath(destination);
        var restore = Environment.GetEnvironmentVariable("RULES_MSBUILD_PARTITION_RESTORE");
        if (restore == "apply" && prepared == "-")
        {
            throw new ArgumentException("Partition Restore apply requires prepared assets");
        }
        // Publication moves products on the same volume after MSBuild releases its workspace.
        using var staging = mode == "action" && target != "DesignTimeBuild" && restore != "create" ? new Scratch(output) : null;
        var root = restore == "create" ? Path.Combine(scratch.Root, "restore") : staging?.Root ?? output;
        var workspace = Directory.CreateDirectory(Path.Combine(root, "workspace")).FullName;
        for (var i = 12; i < args.Length; i += 2)
        {
            Staging.Input(args[i], workspace, args[i + 1]);
        }
        if (isolated == "1")
        {
            var bwrap = new ProcessStartInfo("/usr/bin/env");
            var dotnetRoot = Path.GetDirectoryName(Path.GetFullPath(dotnet))!;
            bwrap.Environment["DOTNET_ROOT"] = dotnetRoot;
            bwrap.Environment["DOTNET_CLI_HOME"] = scratch.Root;
            bwrap.Environment["HOME"] = scratch.Root;
            bwrap.Environment["PATH"] = dotnetRoot + ":/usr/bin:/bin";
            IsolatedDotnet.Apply(bwrap.Environment);
            if (Environment.GetEnvironmentVariable("RULES_MSBUILD_GRAPH_SINGLE_NODE") == "1")
            {
                bwrap.Environment["TMPDIR"] = scratch.Root;
            }
            var preparedPath = prepared == "-" ? "-" : Path.GetFullPath(prepared);
            if (preparedPath != "-" && OperatingSystem.IsLinux())
            {
                var manifestLeaf = Path.Combine(preparedPath, "prepared", "manifest.json");
                if (File.Exists(manifestLeaf))
                {
                    var preparedDir = Path.GetDirectoryName(PreparedPackageStaging.RealPath(manifestLeaf))!;
                    if (Directory.Exists(Path.Combine(preparedDir, ".nuget")))
                    {
                        PreparedPackageStaging.StagePackages(preparedDir, Path.Combine(scratch.Root, "staged"));
                        bwrap.Environment["RULES_MSBUILD_PACKAGES_STAGED"] = "1";
                    }
                }
            }
            foreach (var arg in new[]
            {
                "bash", Path.GetFullPath(sandbox), dotnetRoot, Path.GetFullPath(runner), root,
                Path.GetFullPath(manifest), scratch.Root, target, mode,
                preparedPath, profile
            })
            {
                bwrap.ArgumentList.Add(arg);
            }
            var code = ProcessRunner.Run(bwrap, "Could not start the SDK");
            if (code != 0)
            {
                return code;
            }
            if (mode == "prepare")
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
                    "exec", Path.Combine(Path.GetFullPath(runner), "GraphBuild.dll"), "publish",
                    Path.GetFullPath(manifest), staging.Root, output, target, retain,
                    plan == "-" ? "-" : Path.GetFullPath(plan)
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
        if (Environment.GetEnvironmentVariable("RULES_MSBUILD_GRAPH_SINGLE_NODE") == "1")
        {
            env["TMPDIR"] = scratch.Root;
        }
        if (profile == "1")
        {
            env["RULES_MSBUILD_GRAPH_PROFILE"] = "1";
        }
        if (restore == "apply")
        {
            env["RULES_MSBUILD_PARTITION_ASSETS"] = Path.GetFullPath(prepared);
        }
        var create = restore == "create";
        foreach (var arg in new[] { "exec", Path.Combine(Path.GetFullPath(runner), "GraphBuild.dll"),
            create ? "partition-restore" : "action", workspace, Path.GetFullPath(manifest),
            Path.Combine(create ? scratch.Root : root, "report.json"), create ? output : target })
        {
            start.ArgumentList.Add(arg);
        }
        if (staging != null)
        {
            start.ArgumentList.Add("--publish");
            start.ArgumentList.Add(output);
            start.ArgumentList.Add(retain);
            start.ArgumentList.Add(plan == "-" ? "-" : Path.GetFullPath(plan));
        }
        return ProcessRunner.Run(start, "Could not start the SDK");
    }
}
