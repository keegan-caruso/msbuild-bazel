using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RulesMSBuild.BuildLauncher;

internal static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            if (Environment.GetEnvironmentVariable("RULES_MSBUILD_LAUNCH_REQUEST") is { Length: > 0 } request)
            {
                return Run(SyncLaunch.Configure(request, args));
            }
            if (args is ["install", var binary, var destination])
            {
                File.Copy(binary, destination);
                return 0;
            }
            return args switch
            {
                ["graph", var manifest] when manifest.StartsWith('@') => Graph(File.ReadAllLines(manifest[1..])),
                ["graph", .. var graph] => Graph(graph),
                ["bootstrap", var dotnet, var project, var output, var home, var map, var reuse, var feed] =>
                    Bootstrap(dotnet, Path.GetFullPath(project), Path.GetFullPath(output), home == "1", map == "1", reuse == "1", feed),
                ["metadata", var tree, var index, var expected, var entry, var output, .. var names] => Staging.Metadata(tree, index, expected, entry, output, names),
                ["runtime", var manifest] => Staging.Runtime(manifest.StartsWith('@') ? manifest[1..] : manifest),
                ["copy", var source, var output, var assembly] => Staging.CopyProject(source, output, assembly),
                _ => throw new ArgumentException("Expected graph, bootstrap, metadata, runtime or copy")
            };
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private static ProcessStartInfo Dotnet(string executable, string scratch)
    {
        var start = new ProcessStartInfo(Path.GetFullPath(executable));
        var env = start.Environment;
        env["DOTNET_ROOT"] = Path.GetDirectoryName(start.FileName);
        env["DOTNET_CLI_HOME"] = scratch;
        env["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = env["DOTNET_CLI_TELEMETRY_OPTOUT"] = env["DOTNET_NOLOGO"] = "1";
        env["DOTNET_CLI_USE_MSBUILD_SERVER"] = "false";
        env["MSBUILDUSESERVER"] = "0";
        env["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = env["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
        env["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "true";
        if (OperatingSystem.IsWindows())
        {
            env["USERPROFILE"] = env["TEMP"] = env["TMP"] = env["SystemTemp"] = scratch;
            foreach (var name in new[] { "APPDATA", "LOCALAPPDATA", "PROGRAMFILES" })
            {
                env[name] = Directory.CreateDirectory(Path.Combine(scratch, name)).FullName;
            }
            env["NUGET_PACKAGES"] = Path.Combine(scratch, "packages");
        }
        return start;
    }

    private static int Bootstrap(string dotnet, string project, string output, bool privateHome, bool map, bool reuse, string packages)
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

    private static int Graph(string[] args)
    {
        if (args is not [var dotnet, var runner, var destination, var manifest, var target, "0", _, var mode, var prepared, var profile, var retain, var plan, ..]
            || args.Length % 2 != 0 || mode is not ("prepare" or "action"))
        {
            throw new ArgumentException("Expected ordinary graph action and source/destination pairs");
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
        var start = Dotnet(dotnet, scratch.Root);
        var env = start.Environment;
        env["HOME"] = scratch.Root;
        env["MSBUILDDISABLENODEREUSE"] = "1";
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

    private static int Run(ProcessStartInfo start)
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
