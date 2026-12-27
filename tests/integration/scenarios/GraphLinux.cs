internal sealed partial class Scenario
{
    private void RunSandbox(string root, string sdk, string runner, string contract, string prepared = "-")
    {
        Directory.CreateDirectory(root + "/scratch");
        Directory.CreateDirectory(root + "/output/workspace");
        Run("env", "GRAPH_SDK=" + sdk, "GRAPH_RUNNER=" + runner, "GRAPH_OUTPUT=" + root + "/output",
            "GRAPH_CONTRACT=" + contract, "GRAPH_SCRATCH=" + root + "/scratch", "GRAPH_TARGET=Build",
            "GRAPH_PREPARED=" + prepared, "bash", Rules + "/msbuild/graph-sandbox.sh");
    }

    private void LinuxSandbox()
    {
        Script("sdk/dotnet", """
            #!/bin/bash
            set -eu
            if [[ $3 == stage-packages ]]; then
                mkdir -p "$5/.nuget"
                cp "$4/.nuget/payload" "$5/.nuget/payload"
                exit 0
            fi
            test ! -e /__rules_msbuild_graph/scratch/staged
            readlink /proc/self/ns/pid > /__rules_msbuild_graph/output/self-pid.txt
            readlink /proc/1/ns/pid > /__rules_msbuild_graph/output/init-pid.txt
            printf scratch > /__rules_msbuild_graph/scratch/writable
            printf temporary > /tmp/writable
            test "$(cat /__rules_msbuild_graph/output/workspace/.nuget/payload)" = original
            if touch /__rules_msbuild_graph/sdk/should-not-write 2>/dev/null; then exit 9; fi
            if touch /__rules_msbuild_graph/output/workspace/.nuget/should-not-write 2>/dev/null; then exit 10; fi
            if touch /__rules_msbuild_graph/prepared/prepared/.nuget/should-not-write 2>/dev/null; then exit 11; fi
            """);
        Write("runner/GraphBuild.dll", "sandbox entry point fixture");
        Write(Contract, "{}");
        Write("prepared/prepared/manifest.json", "{}");
        Write("prepared/prepared/.nuget/payload", "original");
        string host = Run("readlink", "/proc/self/ns/pid").Trim();
        RunSandbox(Consumer, Consumer + "/sdk", Consumer + "/runner", Path.GetFullPath(Contract), Consumer + "/prepared");
        string current = Read("output/self-pid.txt").Trim();
        Check(current == Read("output/init-pid.txt").Trim() && current != host, $"PID namespace {current} vs {host}");
        Check(!File.Exists("sdk/should-not-write") && !File.Exists("prepared/prepared/.nuget/should-not-write") &&
              Read("prepared/prepared/.nuget/payload") == "original" && Read("scratch/child/writable") == "scratch", "Sandbox mount permissions");
    }

    private void LinuxPaths()
    {
        int count = Env("GRAPH_PROJECT_COUNT") == "" ? 3 : int.Parse(Env("GRAPH_PROJECT_COUNT"));
        Check(count >= 3, "Provide at least three projects");
        var graph = Chain(count);
        Append(DirectoryProps, $"<!-- {Guid.NewGuid()} -->");
        Run(HostDotnet, SyncArguments(graph["Entry"]!.ToString()));
        foreach (var (name, expected) in new[] { ("producer", "1"), ("relocated-consumer", "1"), ("body-edit", "2"), ("api-edit", "2") })
        {
            if (name == "body-edit") Replace(WCode, "=> 1", "=> 2");
            if (name == "api-edit") Replace(WCode, "{ public", "{ public static int Added() => 3; public");
            string root = Scratch + "/" + name;
            string workspace = root + "/output/workspace/";
            Copy(DirectoryProps, workspace + DirectoryProps);
            Copy("global.json", workspace + "global.json");
            foreach (string file in graph["Projects"]!.AsObject().SelectMany(p => p.Value!["Inputs"]!.Deserialize<string[]>()!))
                Copy(file, workspace + file);
            RunSandbox(root, HostSdk, Path.GetDirectoryName(ManagedTool("GraphBuild"))!, Path.GetFullPath(Contract));
            var report = Json(root + "/output/report.json");
            Check((int)report["evaluatedProjects"]! == count, report.ToString());
            Check(Run(HostDotnet, workspace + $"P{count - 1}/bin/Release/net11.0/P{count - 1}.dll").Trim() == expected, name);
            Console.WriteLine($"{name} {report.ToJsonString()}");
        }
    }

    private void LinuxPrepared(bool generated, bool package)
    {
        var graph = Chain(references: true);
        WorkerProperty(DirectoryProps, $"<!-- {Guid.NewGuid()} -->");
        if (package)
        {
            string path = Scratch + "/package";
            Write(path + "/Package.csproj", SdkProject("<PackageId>ReadOnly.Probe</PackageId>",
                """<ItemGroup><None Include="ReadOnly.Probe.targets" Pack="true" PackagePath="buildTransitive/" /></ItemGroup>"""));
            Write(path + "/Code.cs", "public static class PackageApi { public static int Value => 7; }");
            Write(path + "/ReadOnly.Probe.targets", """
                <Project><Target Name="TryPackageWrite" BeforeTargets="CoreCompile" Condition="'$(AttemptPackageWrite)' == 'true'">
                  <WriteLinesToFile File="$(MSBuildThisFileDirectory)unexpected.txt" Lines="changed" Overwrite="true" />
                </Target></Project>
                """);
            Run(HostDotnet, "pack", path + "/Package.csproj", "-c", "Release", "-o", Consumer + "/.package-source",
                "-p:Version=1.0.0", "-p:NuGetAudit=false", "-p:UseSharedCompilation=false");
            WorkerNode(W0, """<ItemGroup><PackageReference Include="ReadOnly.Probe" Version="1.0.0" /></ItemGroup>""");
            Write("P0/PackageUse.cs", "public static class PackageUse { public static int Value => PackageApi.Value; }");
            graph["Projects"]![W0]!["Inputs"]!.AsArray().Add("P0/PackageUse.cs");
            graph["SharedInputs"]!.AsArray().Add(".package-source/ReadOnly.Probe.1.0.0.nupkg");
        }
        var projects = graph["Projects"]!.AsObject();
        var inputs = graph["SharedInputs"]!.Deserialize<string[]>()!.Concat(projects.Select(p => p.Key)).ToArray();
        var outputs = projects.SelectMany(p => Directory.GetFiles(Path.GetDirectoryName(p.Key)! + "/obj")).ToArray();
        var sources = inputs.Concat(projects.SelectMany(p => p.Value!["Inputs"]!.Deserialize<string[]>()!)).Distinct().ToArray();
        graph["Restore"] = JsonSerializer.SerializeToNode(new { Inputs = inputs, Outputs = outputs });
        Save("contract.json", graph);
        Write(BuildFile, $"""
            load("@rules_msbuild//msbuild:defs.bzl","msbuild_graph","msbuild_graph_runner","msbuild_graph_restore","msbuild_graph_binary")
            msbuild_graph_runner(name="runner")
            msbuild_graph_restore(name="prepare",runner=":runner",contract="contract.json",linux_stable_paths=True,srcs={JsonSerializer.Serialize(inputs)})
            msbuild_graph(name="graph",runner=":runner",contract="contract.json",restore=":prepare",linux_stable_paths=True,srcs={JsonSerializer.Serialize(sources)})
            msbuild_graph_binary(name="app",graph=":graph",assembly="P2/bin/Release/net11.0/P2.dll")
            """);
        void Sync() => Run(HostDotnet, SyncArguments(W2, "--mappings", Scratch + "/mapping.json"));
        if (generated)
        {
            WorkerWrite(Scratch + "/mapping.json", new { projectDefaults = new { preparedRestore = true } });
            Sync();
            Write(BuildFile, "");
            WorkerApp(",linux_stable_paths=True");
        }
        string[] flags = ["--spawn_strategy=linux-sandbox", "--jobs=2"];
        foreach (string row in new[] { "seed", "body", "noop", "props" })
        {
            if (row == "body") Replace(WCode, "=> 1", "=> 2");
            if (row == "props")
            {
                WorkerProperty(DirectoryProps, "<DefineConstants>RESTORE_REFRESH</DefineConstants>");
                if (generated) Sync();
            }
            string trace = Path.Combine(Env("TEST_UNDECLARED_OUTPUTS_DIR"), row + ".execution.json");
            WorkerRun(row == "seed" ? 1 : 2, 3, flags: [.. flags, "--execution_log_json_file=" + trace]);
            var report = Json(GraphReport);
            Check((bool)report["preparedRestore"]!, report.ToString());
            if (package) Check((bool)report["readOnlyPreparedPackages"]! && File.Exists(GraphWorkspace + "/P2/bin/Release/net11.0/Package.dll"), report.ToString());
            int runs = Actions(trace).Count(a => (string?)a["mnemonic"] == "MSBuildGraphRestore" && (bool?)a["cacheHit"] != true);
            Check(runs == (row is "seed" or "props" ? 1 : 0), $"{row}: {runs} Restore actions");
        }
        if (package)
        {
            WorkerProperty(DirectoryProps, "<AttemptPackageWrite>true</AttemptPackageWrite>");
            Contains(Fails(["run", "//:app", .. flags]), "Read-only file system");
        }
    }

    private void ForwardedTypes()
    {
        Write("Probe.csproj", SdkProject("<DefaultItemExcludes>$(DefaultItemExcludes);request.txt</DefaultItemExcludes>", """
            <ItemGroup>
              <AdditionalFiles Include="types.txt" />
              <ForwardedType Include="$([System.IO.File]::ReadAllText('$(MSBuildProjectDirectory)/types.txt'))">
                <Namespace>Qualification</Namespace>
              </ForwardedType>
            </ItemGroup>
            <Import Project="Gen.targets" />
            """));
        Write("types.txt", "Generated");
        Write("Gen.targets", """
            <Project><Target Name="CreateCompileSourceForForwardedTypes" BeforeTargets="CoreCompile">
              <WriteLinesToFile File="$(IntermediateOutputPath)Forwarded.cs" Lines="@(ForwardedType->'namespace %(Namespace) { public class %(Identity) { } }')" Overwrite="true"/>
              <ItemGroup><Compile Include="$(IntermediateOutputPath)Forwarded.cs"/><FileWrites Include="$(IntermediateOutputPath)Forwarded.cs"/></ItemGroup>
            </Target></Project>
            """);
        Write("NuGet.Config", "<configuration><packageSources><clear/></packageSources><fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>");
        Directory.CreateDirectory("packages");
        Write("inputs.json", """{"Inputs":[],"Packages":[]}""");
        WorkerWrite("mapping.json", new { projectDefaults = new
        {
            documents = Document("Gen.targets", ["CreateCompileSourceForForwardedTypes"], []), evaluationItems = new[] { "ForwardedType" }
        }});
        string[] args = SyncArguments("Probe.csproj", "--framework", "net11.0", "--inputs", Path.GetFullPath("inputs.json"),
            "--runfiles", Path.GetFullPath("packages"), "--mappings", Path.GetFullPath("mapping.json"));
        Run(HostDotnet, args);
        string mapping = Read("mapping.json");
        Replace("mapping.json", Hash("Gen.targets"), new string('0', 64));
        Contains(RunFails(HostDotnet, args), "Custom document contract changed: Gen.targets");
        Write("mapping.json", mapping);
        var contract = Json(Contract);
        var project = contract["Projects"]!.AsObject().Single().Value!;
        var node = project["Configurations"]?.AsArray().Single() ?? project;
        var inputs = contract["SharedInputs"]!.Deserialize<string[]>()!.Union(node["Inputs"]!.Deserialize<string[]>()!).Append("request.txt");
        Write(BuildFile, $"""
            load("@rules_msbuild//msbuild:defs.bzl","msbuild_graph","msbuild_graph_runner")
            msbuild_graph_runner(name="runner")
            msbuild_graph(name="graph",runner=":runner",contract="graph.generated.json",srcs={JsonSerializer.Serialize(inputs)},linux_stable_paths=True,retain_intermediates=True)
            """);
        var rows = new List<(string Name, string Digest)>();
        foreach (string row in new[] { "baseline", "edit", "restore" })
        {
            string type = row == "edit" ? "EditedGenerated" : "Generated";
            Write("types.txt", type);
            Write("request.txt", Guid.NewGuid().ToString());
            string log = Bazel(["build", "//:graph", "--output_groups=+intermediates", "--jobs=1", .. WorkerFlags]);
            Write(Env("TEST_UNDECLARED_OUTPUTS_DIR") + "/" + row + ".log", log);
            Check((int)Json(GraphReport)["evaluatedProjects"]! == 1, row);
            Contains(Read("bazel-bin/graph.graph/intermediates/obj/Release/net11.0/Forwarded.cs"), "public class " + type + " ");
            rows.Add((row, Hash(GraphWorkspace + "/bin/Release/net11.0/Probe.dll")));
        }
        Check(rows[0].Digest != rows[1].Digest && rows[0].Digest == rows[2].Digest, "Assembly hash did not track metadata");
        WorkerWrite(Env("TEST_UNDECLARED_OUTPUTS_DIR") + "/summary.json", new
        {
            rows = rows.Select(row => new { @case = row.Name, assemblySha256 = row.Digest }), changedDocumentRejected = true
        });
    }
}
