using System.Xml.Linq;

internal sealed partial class Qualification
{
    private const string DebugFolder = "bin/Debug/net11.0";
    private static readonly string[] Projects = ["App", "Library"];

    private static SortedDictionary<string, string> Artifacts(string root)
    {
        var files = new SortedDictionary<string, string>();
        foreach (string project in Projects)
            foreach (string file in Directory.GetFiles(Combine(root, project, DebugFolder)))
                if (GetExtension(file) is ".dll" or ".pdb") files.Add(GetRelativePath(root, file), Digest(file));
        Require(files.Count == 6, "Expected App and Library DLL/PDB pairs, including the reference copy");
        return files;
    }

    // Executed by MSBuild instead of SDK compilation on each full watch restart.
    private void Handoff(string root)
    {
        var config = Read(Combine(root, "watch-config.json"));
        string workspace = (string)config["workspace"]!;
        var env = config["environment"]!.Deserialize<Dictionary<string, string>>()!;
        env["BASH_ENV"] = null!;
        string[] startup = config["startup"]!.Deserialize<string[]>()!;
        var start = new ProcessStartInfo(startup[0]) { WorkingDirectory = workspace, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in startup.Skip(1).Concat(["build", "//:graph", "--output_groups=+intermediates", "--jobs=2"]))
            start.ArgumentList.Add(argument);
        foreach (var (key, value) in env) start.Environment[key] = value;
        var result = Execute(start, 600);
        Require(result.Status == 0, result.Log);
        string graph = Combine(workspace, "bazel-bin/graph.graph");
        foreach (string project in Projects)
            foreach (string folder in new[] { DebugFolder, "obj/Debug/net11.0" })
            {
                string destination = Combine(workspace, project, folder);
                foreach (string tree in new[] { "intermediates", "workspace" })
                {
                    string source = Combine(graph, tree, project, folder);
                    if (!Directory.Exists(source)) continue;
                    foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                    {
                        string target = Combine(destination, GetRelativePath(source, file));
                        Directory.CreateDirectory(GetDirectoryName(target)!);
                        // dotnet watch may still hold the previous PDB open.
                        string temporary = target + ".pending";
                        File.Copy(file, temporary, true);
                        File.SetAttributes(temporary, FileAttributes.Normal);
                        File.Move(temporary, target, true);
                    }
                }
            }
        var row = new { time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d,
            library = Digest(Combine(graph, "workspace/Library", DebugFolder, "Library.dll")) };
        File.AppendAllText(Combine(root, "handoffs.jsonl"), Literal(row) + "\n");
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    private void Watch(Options options)
    {
        string root = NewRoot(options.Paths(1).Single());
        string workspace = Directory.CreateDirectory(Combine(root, "source workspace")).FullName;
        string build = Module(workspace), source = Combine(workspace, "Library/Value.cs");
        string graph = Combine(workspace, "bazel-bin/graph.graph/workspace");
        foreach (string project in Projects)
        {
            Directory.CreateDirectory(Combine(workspace, project));
            string extra = project == "App" ? """<OutputType>Exe</OutputType></PropertyGroup><ItemGroup><ProjectReference Include="../Library/Library.csproj"/></ItemGroup>""" : "</PropertyGroup>";
            File.WriteAllText(Combine(workspace, project, project + ".csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework>" +
                "<ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><UseAppHost>false</UseAppHost>" + extra + "</Project>");
        }
        File.WriteAllText(source, """
            using System.Runtime.CompilerServices;
            public static class Value { [MethodImpl(MethodImplOptions.NoInlining)] public static string Read() => "before"; }
            """);
        File.Copy(Combine(Here, "Applications/WatchProbe.cs.txt"), Combine(workspace, "App/Program.cs"));
        const string sync = "load(\"@rules_msbuild//msbuild:sync.bzl\",\"msbuild_sync\")\nmsbuild_sync(name=\"sync\",projects=[\"App/App.csproj\"],configuration=\"Debug\")\n";
        void Declare(string path, string extra = "") => File.WriteAllText(build, sync +
            $"load(\":graph.generated.bzl\",\"app_graph\")\napp_graph(name=\"graph\",retain_intermediates=True,debug_source_root={Literal(path)}{extra})\n");
        string[] startup = ["--nosystem_rc", "--nohome_rc", "--noworkspace_rc", "--output_base=" + Combine(root, "bazel")];
        Dictionary<string, string> env = new()
        {
            ["DOTNET_CLI_HOME"] = Combine(root, "home"), ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false", ["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false",
            ["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "true", ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "false",
            ["MSBUILDUSESERVER"] = "0", ["MSBUILDDISABLENODEREUSE"] = "1", ["UseSharedCompilation"] = "false",
            ["USE_BAZEL_VERSION"] = Version
        };
        if (Environment.GetEnvironmentVariable("BAZELISK_HOME") is string home) env["BAZELISK_HOME"] = home;
        Result Invoke(string log, params string[] args) =>
            Run(workspace, [.. startup, .. args], Combine(root, log + ".log"), 600, environment: env);
        try
        {
            File.WriteAllText(build, sync);
            Invoke("sync", "run", "//:sync", "--jobs=2");
            Declare(workspace);
            Invoke("build", "build", "//:graph", "--jobs=2");
            var baseline = Artifacts(graph);
            string binary = Invoke("sdk", "cquery", "@dotnet//:dotnet", "--output=files").Lines.Single(l => l.StartsWith("external/") && l.EndsWith("/sdk/dotnet"));
            string dotnet = Resolved(Combine(Invoke("execution-root", "info", "execution_root").Output.Trim(), binary));
            string sdk = GetDirectoryName(dotnet)!;
            string version = Run(workspace, ["--version"], Combine(root, "sdk-version.log"), executable: dotnet, environment: env).Output.Trim();
            Require(version == "11.0.100", version);
            env["DOTNET_ROOT"] = env["DOTNET_ROOT_ARM64"] = sdk;
            env["DOTNET_HOST_PATH"] = dotnet;
            env["DOTNET_MULTILEVEL_LOOKUP"] = "0";
            env["DOTNET_WATCH_SUPPRESS_EMOJIS"] = env["DOTNET_WATCH_SUPPRESS_LAUNCH_BROWSER"] = env["DOTNET_WATCH_SUPPRESS_BROWSER_REFRESH"] = "1";
            string[] command = [Bazel, .. Env("RULES_MSBUILD_BAZEL_MODE", "server") == "batch" ? new[] { "--batch" } : Array.Empty<string>(), .. startup];
            Write(Combine(root, "watch-config.json"), new { workspace, startup = command, environment = env });

            // Retain the callback so the interactive scripts survive a checkout rebuild.
            foreach (string file in Directory.GetFiles(AppContext.BaseDirectory, "Applications.*"))
                File.Copy(file, Combine(root, GetFileName(file)));
            string target = Combine(root, "watch.targets");
            string callback = $"{Quote(dotnet)} {Quote(Combine(root, "Applications.dll"))} handoff {Quote(root)}";
            new XElement("Project",
                new XElement("PropertyGroup", new XElement("PathMap", $"{workspace}={workspace},{sdk}=/_/sdk")),
                new XElement("Target", new XAttribute("Name", "BazelWatchBaseline"), new XAttribute("BeforeTargets", "CoreCompile"),
                    new XAttribute("Condition", "'$(BazelWatchHandoff)'=='true' and '$(DesignTimeBuild)'!='true' and '$(MSBuildProjectName)'=='App'"),
                    new XElement("Error", new XAttribute("Condition", "'$(SkipCompilerExecution)'!='true'"), new XAttribute("Text", "SDK compilation must remain disabled")),
                    new XElement("Exec", new XAttribute("Command", callback)))).Save(target);
            Handoff(root);
            Require(Artifacts(workspace).SequenceEqual(baseline), "Initial copy differs");
            var result = new JsonObject { ["sdk"] = version, ["bazel"] = Version,
                ["sourceRevision"] = Run(Rules, ["rev-parse", "HEAD"], executable: "git").Output.Trim() };
            foreach (bool hot in new[] { true, false })
            {
                string name = hot ? "watch" : "watch-restart";
                string[] flags = hot ? [] : ["--no-hot-reload", "--non-interactive"];
                string[] watch = [dotnet, "watch", .. flags, "--verbose", "--project", Combine(workspace, "App/App.csproj"),
                    "run", "--configuration", "Debug", "--property:CustomAfterMicrosoftCommonTargets=" + target,
                    "--property:BazelWatchHandoff=true", "--property:SkipCompilerExecution=true"];
                File.WriteAllText(Combine(root, name + ".sh"), "#!/usr/bin/env bash\nset -eu\ncd " + Quote(workspace) + "\n" +
                    string.Concat(env.Select(e => $"export {e.Key}={Quote(e.Value)}\n")) + "exec " + string.Join(" ", watch.Select(Quote)) + "\n");
                CheckWatch(root, workspace, graph, source, env, watch, name, hot, result, baseline);
                if (hot) Write(Combine(root, "workflow.json"), result);
            }

            var previous = Artifacts(graph);
            Declare(Combine(root, "another source directory"));
            Invoke("different-mapping", "build", "//:graph", "--jobs=2");
            Require(!previous.SequenceEqual(Artifacts(graph)), "Mapping did not change PDBs");
            const string unsupported = "debug_source_root requires an ordinary fresh Build";
            void Reject(string log, string reason, string target = "//:graph")
            {
                var failure = Run(workspace, [.. startup, "build", target, "--jobs=2"], Combine(root, log + ".log"), 600, false, environment: env);
                Require(failure.Log.Contains(reason), failure.Log);
            }
            int index = 0;
            foreach (string invalid in new[] { "relative", Combine(root, "bad,root"), Combine(root, "bad=root"), Combine(root, "bad;root") })
            {
                Declare(invalid);
                Reject($"invalid-root-{index++}", "Debug source root must be an absolute directory without PathMap separators");
            }
            Declare(workspace, ",target=\"DesignTimeBuild\"");
            Reject("unsupported-target", unsupported);
            Declare(workspace, ",linux_stable_paths=True");
            Reject("unsupported-linux_stable_paths", unsupported);
            Declare(workspace);
            File.AppendAllText(build, "load(\"@rules_msbuild//msbuild:defs.bzl\",\"msbuild_graph_restore\")\n" +
                "msbuild_graph_restore(name=\"unsupported_restore\",runner=\":graph_runner\",contract=\"graph.generated.json\"," +
                $"srcs=[\"global.json\"],optional_restore=True,debug_source_root={Literal(workspace)})\n");
            Reject("unsupported-restore", unsupported, "//:unsupported_restore");
            Declare(workspace);
            string manifest = Combine(workspace, "graph.generated.json");
            byte[] original = File.ReadAllBytes(manifest);
            var contract = Read(manifest);
            contract["Properties"]!["Configuration"] = "Release";
            try
            {
                Write(manifest, contract);
                Reject("unsupported-release", "Debug source root requires Debug configuration for every graph node");
            }
            finally { File.WriteAllBytes(manifest, original); }
            Invoke("restore-interactive-baseline", "build", "//:graph", "--jobs=2");
            Handoff(root);
            result["invalidRootsRejected"] = index;
            result["unsupportedCombinationsRejected"] = 7;
            result["mappingChangesPdb"] = true;
            string[] files = ["msbuild/graph.bzl", "tools/GraphBuild/GraphInputs.cs", "tools/GraphBuild/GraphRunOptions.cs",
                "tools/GraphBuild/GraphRunner.cs", "tools/ProjectSync/GraphGenerator.cs", "examples/quickstart/graph.generated.bzl",
                "examples/catalog-web/graph.generated.bzl", "tests/graph_build/Applications/Watch.cs", "tests/graph_build/Applications/WatchProbe.cs.txt",
                "tests/graph_build/watch_terminal.py"];
            result["sourceFiles"] = JsonSerializer.SerializeToNode(files.ToDictionary(path => path, path => Digest(Combine(Rules, path))));
            Write(Combine(root, "result.json"), result);
        }
        finally { Invoke("shutdown", "shutdown"); }
    }
}
