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
        WindowsSdk();
        Environment.SetEnvironmentVariable("DOTNET_ROOT", HostSdk);
        Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", HostDotnet);
        switch (probe)
        {
            case "graph_tools": BoundTool(false); break;
            case "graph_task_host": BoundTool(true); break;
            case "graph_native_tools": NativeGenerator(); break;
            case "graph_mappings": MappedTask(); break;
            case "graph_protocols": case "graph_coverage": Protocols(sharding: probe == "graph_coverage"); break;
            case "graph_executable_smoke": ExecutableSmoke(); break;
            case "graph_consumer": GraphConsumer(); break;
            case "graph_partitions": case "graph_shared_restore": case "graph_reference_inputs": case "graph_deep":
                PartitionChecks(probe); break;
            case "graph_independent_restore": IndependentRestore(); break;
            case "graph_forwarded_types": ForwardedTypes(); break;
            case "graph_prepared": case "graph_generated_restore": case "graph_read_only_packages":
                PreparedGraph(probe == "graph_generated_restore", probe == "graph_read_only_packages"); break;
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

    private void GraphConsumer()
    {
        Save("contract.json", Chain());
        var original = Read(W2);
        WorkerNode(W2, """
            <Target Name="ProbeOptions" BeforeTargets="CoreCompile">
              <Error Condition="'$(Probe)' != 'one,two=three' Or '$(Second)' != 'ok' Or '$(Option)' != 'cli value' Or '$(FromTarget)' != 'ok'" Text="Graph options lost" />
            </Target>
            """);
        const string test = "//:app_test";
        string program = Read("P2/Code.cs"), dependency = Read(WCode);
        void CheckTest()
        {
            Bazel("test", test, "--test_output=errors", "--nocache_test_results");
            Write("P2/Code.cs", "System.Environment.Exit(7);");
            Contains(Fails("test", test, "--test_output=errors", "--nocache_test_results"), "FAILED");
            Write("P2/Code.cs", program);
        }

        Write(BuildFile, """
            load("@rules_msbuild//msbuild:defs.bzl","msbuild_graph","msbuild_graph_test")
            msbuild_graph(name="app",contract="contract.json",srcs=glob(["P*/*.cs","P*/*.csproj"])+["Directory.Build.props","global.json"],
                env=select({"//conditions:default": {"FromTarget":"ok"}}),
                args=select({"//conditions:default": ["-p:Option=target"]}))
            msbuild_graph_test(name="app_test",graph=":app",assembly="P2/bin/Release/net11.0/P2.dll")
            """);
        const string env = "--@rules_msbuild//msbuild:env=", args = "--@rules_msbuild//msbuild:args=";
        foreach (var native in new[] { "true", "false" })
            Bazel("build", "//:app", "--@rules_msbuild//msbuild:native_helpers=" + native,
                env + "Probe=one,two=three", env + "Second=ok", args + "-p:Option=first", args + "-p:Option=cli value");
        Contains(Fails("build", "//:app", env + "BAD"), "expects NAME=value");
        Contains(Fails("build", "//:app", env + "Path=bad"), "Reserved graph environment name");
        Contains(Fails("build", "//:app", args + "-p:PathMap=bad"), "Reserved or conflicting graph property");
        Write(W2, original);
        CheckTest();

        const string other = """System.Console.WriteLine("other");""";
        Write("Other/Other.csproj", SdkProject("<OutputType>Exe</OutputType>"));
        Write("Other/Code.cs", other);
        const string sync = """
            load("@rules_msbuild//msbuild:defs.bzl","msbuild_sync")
            msbuild_sync(name="sync",projects=["P2/P2.csproj","Other/Other.csproj"])

            """;
        Write(BuildFile, sync);
        PackageSync();
        foreach (string target in new[] { "Build", "Publish" })
        {
            var options = target == "Publish" ? ",target=\"Publish\"" : "";
            Write(BuildFile, sync + $$"""
                load(":graph.generated.bzl","app_graph")
                load("@rules_msbuild//msbuild:defs.bzl","msbuild_graph_test","msbuild_graph_binary","msbuild_graph_layout","msbuild_layout")
                app_graph(name="app"{{options}})
                msbuild_graph_test(name="app_test",graph=":app",project="P2/P2.csproj")
                msbuild_graph_binary(name="run_app",graph=":app",project="P2/P2.csproj")
                msbuild_graph_layout(name="published",graph=":app",project="P2/P2.csproj")
                msbuild_layout(name="composed",paths={":published":"app"})
                """);
            CheckTest();
            Write("P2/Code.cs", "System.Environment.Exit(P1.Value() == 1 ? 0 : 7);");
            Bazel("run", "//:run_app");
            if (target == "Publish")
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
            Write(WCode, dependency);
            Write("P2/Code.cs", program);
            Write("Other/Code.cs", other);
        }
        ContractLaunchers();
    }

    private void ContractLaunchers()
    {
        Write("Other/Other.csproj", SdkProject(Exe + "<AssemblyName>Custom App</AssemblyName>"));
        Write(BuildFile, """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_contract", "msbuild_graph", "msbuild_graph_binary", "msbuild_graph_layout", "msbuild_graph_test")
            msbuild_contract(name="contract", projects=["Other/Other.csproj", "P0/P0.csproj"],
                srcs=["Other/Other.csproj", "Other/Code.cs", "P0/P0.csproj", "P0/Code.cs", "global.json", "Directory.Build.props"])
            msbuild_graph(name="build", contract=":contract")
            msbuild_graph(name="publish", contract=":contract", target="Publish")
            msbuild_graph_binary(name="run_app", graph=":publish", project="Other/Other.csproj", framework="net11.0")
            msbuild_graph_test(name="app_test", graph=":publish", project="Other/Other.csproj")
            msbuild_graph_layout(name="published", graph=":publish", project="Other/Other.csproj")
            msbuild_graph_layout(name="library", graph=":build", project="P0/P0.csproj")
            msbuild_graph_binary(name="invalid", graph=":build", project="P0/P0.csproj")
            msbuild_graph_binary(name="fallback", graph=":build", assembly="Other/bin/Release/net11.0/Custom App.dll")
            """);
        Bazel("build", "//:published", "//:library");
        Check(File.Exists("bazel-bin/published.layout/Custom App.dll"), "Missing custom publish output");
        Check(File.Exists("bazel-bin/library.layout/P0.dll"), "Missing library layout");
        Contains(Bazel("run", "//:run_app"), "other");
        Bazel("test", "//:app_test", "--test_output=errors");
        Contains(Bazel("run", "//:fallback"), "other");
        Contains(Fails("build", "//:invalid"), "require an executable project");
    }
}
