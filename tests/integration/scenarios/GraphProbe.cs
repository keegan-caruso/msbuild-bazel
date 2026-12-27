internal sealed partial class Scenario
{
    private static string HostDotnet => Environment.ProcessPath!;
    private static string HostSdk => Path.GetDirectoryName(HostDotnet)!;
    private static string SdkVersion => Json("global.json")["sdk"]!["version"]!.ToString();
    private string ManagedTool(string name) => Path.Combine(runfiles, Env("GRAPH_" + name.ToUpperInvariant()), name + ".dll");
    private string[] SyncArguments(params string[] args) =>
        [ManagedTool("ProjectSync"), Consumer, Path.Combine(HostSdk, "sdk", SdkVersion), .. args];

    private void GraphProbe(string probe)
    {
        // Reuse the quickstart module and pin, but author the entire consumer under test.
        foreach (var item in Directory.GetFileSystemEntries(Consumer))
            if (Path.GetFileName(item) is not (ModuleFile or "global.json")) Delete(item);
        if (OperatingSystem.IsWindows())
            Replace(ModuleFile, "global_json = ", $"platforms = [\"{Rid}\"], global_json = ");
        Environment.SetEnvironmentVariable("DOTNET_ROOT", HostSdk);
        Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", HostDotnet);
        switch (probe)
        {
            case "graph_tools": BoundTool(false); break;
            case "graph_task_host": BoundTool(true); break;
            case "graph_native_tools": NativeGenerator(); break;
            case "graph_mappings": MappedTask(); break;
            case "graph_protocols": case "graph_sharding": case "graph_coverage": Protocols(probe); break;
            case "graph_executable_smoke": ExecutableSmoke(); break;
            case "graph_executable_launcher": Launcher(); break;
            case "graph_consumer": case "graph_synced": case "graph_publish":
            case "graph_stable": case "graph_stable_synced": case "graph_stable_publish":
                GraphConsumer(probe); break;
            case "graph_partitions": case "graph_shared_restore": case "graph_reference_inputs": case "graph_deep":
                PartitionChecks(probe); break;
            case "graph_independent_restore": IndependentRestore(); break;
            case "graph_static_restore": StaticRestore(); break;
            case "graph_forwarded_types": ForwardedTypes(); break;
            case "graph_sandbox": LinuxSandbox(); break;
            case "graph_paths": LinuxPaths(); break;
            case "graph_prepared": case "graph_generated_restore": case "graph_read_only_packages":
                LinuxPrepared(probe == "graph_generated_restore", probe == "graph_read_only_packages"); break;
            case "graph_framework": FrameworkReferences(); break;
            default: throw new ArgumentException(probe);
        }
    }

    private static string SdkProject(string properties = "", string items = "") =>
        $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework>{properties}</PropertyGroup>{items}</Project>""";

    private static JsonNode Chain(int count = 3, bool references = false, bool restored = false)
    {
        var graph = GraphChain.Create(Environment.CurrentDirectory, count, SdkVersion, args => Run(HostDotnet, args));
        graph["SharedInputs"]!.AsArray().Add("global.json");
        if (references) graph["Properties"]!["DisableTransitiveProjectReferences"] = "true";
        for (int i = 0; i < count; i++)
        {
            var project = graph["Projects"]![$"P{i}/P{i}.csproj"]!;
            if (!restored) project["Inputs"] = new JsonArray($"P{i}/P{i}.csproj", $"P{i}/Code.cs");
            if (!references) continue;
            project["ReferenceBoundary"] = true;
            var copies = new JsonObject();
            for (int j = 0; j < i; j++)
                foreach (string extension in new[] { "dll", "pdb" })
                    copies[$"P{i}/bin/Release/net11.0/P{j}.{extension}"] = $"P{j}/bin/Release/net11.0/P{j}.{extension}";
            project["DependencyCopies"] = copies;
        }
        return graph;
    }

    private void GraphConsumer(string probe)
    {
        bool stable = probe.Contains("stable"), publish = probe.Contains("publish"), sync = publish || probe.Contains("synced");
        Save("contract.json", Chain());
        string settings = stable ? ",linux_stable_paths=True" : "";
        if (sync)
        {
            Write("Other/Other.csproj", SdkProject("<OutputType>Exe</OutputType>"));
            Write("Other/Code.cs", """System.Console.WriteLine("other");""");
            Write(BuildFile, """
                load("@rules_msbuild//msbuild:sync.bzl","msbuild_sync")
                msbuild_sync(name="sync",projects=["P2/P2.csproj","Other/Other.csproj"])

                """);
            if (publish) settings += ",target=\"Publish\"";
            PackageSync();
            Append(BuildFile, $$"""
                load(":graph.generated.bzl","app_graph")
                load("@rules_msbuild//msbuild:defs.bzl","msbuild_graph_test","msbuild_graph_binary","msbuild_graph_layout","msbuild_layout")
                app_graph(name="app"{{settings}})
                msbuild_graph_test(name="app_test",graph=":app",project="P2/P2.csproj")
                msbuild_graph_binary(name="run_app",graph=":app",project="P2/P2.csproj")
                msbuild_graph_layout(name="published",graph=":app",project="P2/P2.csproj")
                msbuild_layout(name="composed",paths={":published":"app"})
                """);
        }
        else Write(BuildFile, $"""
            load("@rules_msbuild//msbuild:defs.bzl","msbuild_graph","msbuild_graph_runner","msbuild_graph_test")
            msbuild_graph_runner(name="runner")
            msbuild_graph(name="app",runner=":runner",contract="contract.json",srcs=glob(["P*/*.cs","P*/*.csproj"])+["Directory.Build.props","global.json"]{settings})
            msbuild_graph_test(name="app_test",graph=":app",assembly="P2/bin/Release/net11.0/P2.dll")
            """);
        const string test = "//:app_test";
        Bazel("test", test, "--test_output=errors");
        Write("P2/Code.cs", "System.Environment.Exit(7);");
        Contains(Fails("test", test, "--test_output=errors"), "FAILED");
        if (!sync) return;
        Write("P2/Code.cs", "System.Environment.Exit(P1.Value() == 1 ? 0 : 7);");
        Bazel("run", "//:run_app");
        if (publish)
        {
            Bazel("build", "//:composed");
            foreach (var name in new[] { "P2.dll", "P2.runtimeconfig.json", "P1.dll", "P0.dll" })
                Check(File.Exists("bazel-bin/composed.layout/app/" + name), name);
        }
        foreach (string file in Directory.EnumerateFileSystemEntries("bazel-bin/run_app.runtime", "*", SearchOption.AllDirectories))
            Check(new FileInfo(file).LinkTarget == null, file);
        Bazel("test", test);
        Write("Other/Code.cs", """System.Console.WriteLine("changed unrelated app");""");
        Contains(Bazel("test", test), "(cached)");
        Replace(WCode, "=> 1", "=> 2");
        Contains(Fails("test", test), "FAILED");
    }
}
