using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RulesMSBuild.BuildLauncher;

internal static class GraphDispatch
{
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
        File.WriteAllText(config, "<configuration><packageSources><clear/></packageSources><fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>");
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
        return Run(start);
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
            foreach (var arg in new[]
            {
                "bash", Path.GetFullPath(sandbox), dotnetRoot, Path.GetFullPath(runner), root,
                Path.GetFullPath(manifest), scratch.Root, target, mode,
                prepared == "-" ? "-" : Path.GetFullPath(prepared), profile
            })
            {
                bwrap.ArgumentList.Add(arg);
            }
            var code = Run(bwrap);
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
                return Run(publish);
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
        return Run(start);
    }

    internal static int Run(ProcessStartInfo start)
    {
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the SDK");
        void Cancel(PosixSignalContext context)
        {
            context.Cancel = true;
            try
            {
                child.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (child.HasExited)
            {
                // Completed concurrently with cancellation.
            }
        }
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Cancel);
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Cancel);
        child.WaitForExit();
        return child.ExitCode;
    }
}
