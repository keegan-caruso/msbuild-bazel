internal sealed partial class Scenario
{
    void GraphLayouts()
    {
        Copy(BuildFile + ".in", BuildFile);
        WorkerSync();
        Append(BuildFile, """
            load(":graph.generated.bzl", "app_graph")
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_layout", "msbuild_graph_layouts", "msbuild_layout")
            app_graph(name="graph")
            msbuild_graph_layout(name="p0",graph=":graph",project="P0/P0.csproj",framework="net10.0")
            msbuild_graph_layout(name="p1",graph=":graph",project="P1/P1.csproj",framework="net10.0")
            msbuild_graph_layout(name="p2",graph=":graph",project="P2/P2.csproj",framework="net10.0")
            msbuild_layout(name="legacy",paths={":p0":"lib",":p1":"lib",":p2":"app"})
            msbuild_graph_layouts(name="batch",graph=":graph",projects={
                "P0/P0.csproj|net10.0":"lib",
                "P1/P1.csproj|net10.0":"lib",
                "P2/P2.csproj|net10.0":"app",
            })
            """ + "\n");
        string[] Inventory(string root) => Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .Order().Select(f => $"{Path.GetRelativePath(root, f)} {Hash(f)} {FileModeBits(f)}").ToArray();
        void Compare()
        {
            Bazel("build", "//:batch", "//:legacy", "--disk_cache=", "--remote_cache=");
            const string batch = "bazel-bin/batch.layout";
            Check(File.Exists(batch + "/lib/P0.dll") && File.Exists(batch + "/app/P2.dll") &&
                Inventory(batch).SequenceEqual(Inventory("bazel-bin/legacy.layout")), "Batched layout bytes and modes");
        }
        Compare();
        Check(Read(WCode).Split("=> 1;").Length == 2, WCode);
        Replace(WCode, "=> 1;", "=> 7;");
        Compare();
        var actions = BazelStdout("aquery", """mnemonic("MSBuildGraphLayout", //:batch)""", "--output=text");
        Check(actions.Split("Mnemonic: MSBuildGraphLayout").Length == 2, actions);
        Write("Z.so", "native");
        Write("a.so", "native");
        const string settings = """
            graph=":graph",version="10.0.0",target_framework="net10.0",target_framework_moniker=".NETCoreApp,Version=v10.0",runtime_identifier="linux-arm64",build_id="fixture"
            """;
        Append(BuildFile, $$"""
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_runtime_layout")
            projects = ["P0/P0.csproj|net10.0","P1/P1.csproj|net10.0"]
            members = {"a.so":"shared/Microsoft.NETCore.App/10.0.0/a.so","Z.so":"shared/Microsoft.NETCore.App/10.0.0/Z.so","global.json":"build/global.json"}
            msbuild_runtime_layout(name="framework",projects=projects,native=members,{{settings}})
            msbuild_runtime_layout(name="reverse",projects=list(reversed(projects)),native=dict(reversed(members.items())),{{settings}})
            msbuild_runtime_layout(
                name="web",projects=projects,framework_name="Microsoft.AspNetCore.App",base_layout=":framework",
                build_info="web.json",data={"global.json":"web/global.json"},{{settings}}
            )
            """ + "\n");
        Bazel("build", "//:framework", "//:reverse", "//:web");
        const string root = "bazel-bin/framework.layout/", shared = root + "shared/Microsoft.NETCore.App/10.0.0/";
        Check(Inventory(root).SequenceEqual(Inventory("bazel-bin/reverse.layout")), "Runtime layout depends on asset order");
        var info = Json(root + "runtime-build.json");
        string[] expected = ["P0.dll", "P1.dll"];
        Check(info["managed"]!.AsObject().Select(x => x.Key).Order().SequenceEqual(expected), info.ToString());
        Check((string)info["graphContractSha256"]! == Hash(Contract), "Contract hash");
        var deps = Json(shared + "Microsoft.NETCore.App.deps.json");
        var assets = deps["targets"]![(string)deps["runtimeTarget"]!["name"]!]!["Microsoft.NETCore.App.Runtime.linux-arm64/10.0.0"]!;
        Check(assets["runtime"]!.AsObject().Select(x => x.Key).Order().SequenceEqual(expected), assets.ToString());
        Check(assets["native"]!.AsObject().Select(x => x.Key).SequenceEqual(["Z.so", "a.so"]), assets.ToString());
        Check(Read(shared + ".version") == "fixture\n10.0.0\n", "Runtime build ID");
        const string web = "bazel-bin/web.layout/", webShared = web + "shared/Microsoft.AspNetCore.App/10.0.0/";
        Check(Hash(web + "web/global.json") == Hash("global.json") && Hash(web + "runtime-build.json") == Hash(root + "runtime-build.json"),
            "Web layout data or base receipt changed");
        var options = Json(webShared + "Microsoft.AspNetCore.App.runtimeconfig.json")["runtimeOptions"]!;
        Check((string?)options["rollForward"] == "LatestPatch" && (string?)options["framework"]!["name"] == "Microsoft.NETCore.App" &&
            (string?)options["framework"]!["version"] == "10.0.0" && (string?)Json(web + "web.json")["graphContractSha256"] == Hash(Contract),
            "Incorrect web framework metadata");
        Check(Hash(webShared + "P0.dll") == Hash(shared + "P0.dll"), "Web runtime assembly mismatch");
        var before = Hash(shared + "P0.dll");
        Replace(WCode, "=> 7;", "=> 11;");
        Bazel("build", "//:framework");
        Check(Hash(shared + "P0.dll") != before, "Runtime layout did not change");
    }

    void PackPublishHooks()
    {
        foreach (var project in new[] { W0, W1, W2 })
            WorkerProperty(project, "<PackageOutputPath>bin/$(Configuration)/$(TargetFramework)/</PackageOutputPath>");
        Append(DirectoryProps, $"<!-- Seed control: {Path.GetFileName(Scratch)} -->\n");
        Write("PDiscovery/member.txt", "unselected evaluation member\n");
        WorkerNode(DirectoryProps, """<ItemGroup><DiscoveryFiles Include="$(MSBuildThisFileDirectory)PDiscovery/*.txt;not-a-file" /></ItemGroup>""");
        string[] hooks = ["Build", "Pack", "Publish"];
        Write(DirectoryTargets, "<Project>" + string.Concat(hooks.Select(h => $"""
            <Target Name="Observe{h}" {(h == "Build" ? "Before" : "After")}Targets="{h}"><WriteLinesToFile File="$(IntermediateOutputPath)hooks.txt" Lines="{h}" Overwrite="false" /></Target>
            """)) + "</Project>\n");
        WorkerWrite("mappings.json", new { projectDefaults = new { evaluationItems = new[] { "DiscoveryFiles" },
            referenceBoundary = true, documents = WorkerDocs(DirectoryTargets, hooks.Select(h => "Observe" + h).ToArray()) } });
        Write(BuildFile, """
            load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")
            msbuild_sync(name="sync",mappings="mappings.json",projects=["P2/P2.csproj"],srcs=glob(["P*/**","global.json","Directory.Build.*"]),package_build=True,resolve_references=True)
            """ + "\n");
        WorkerSync();
        Append(BuildFile, """
            load(":graph.generated.bzl","app_graph")
            app_graph(name="pack",target="Pack", retain_intermediates=True)
            app_graph(name="publish",target="Publish", retain_intermediates=True)
            """ + "\n");
        Bazel("build", "//:pack", "//:publish", "--remote_cache=", "--disk_cache=", "--jobs=1");
        foreach (var target in hooks.Skip(1))
        {
            string dir = $"bazel-bin/{target.ToLowerInvariant()}.graph";
            var report = Json(dir + "/report.json");
            Check((int)report["compilerTasks"]! >= 3 && !report.AsObject().ContainsKey("buildSeedHits"), report.ToString());
            Check(File.ReadAllLines(dir + "/intermediates/P2/obj/Release/net10.0/hooks.txt").SequenceEqual(["Build", target]), target);
        }
        Check(Directory.GetDirectories("bazel-bin/pack.graph/workspace", "P*").Any(p =>
            Directory.Exists(p + "/bin/Release") && Directory.EnumerateFiles(p + "/bin/Release", "*.nupkg", SearchOption.AllDirectories).Any()), "Pack");
        Check(File.Exists("bazel-bin/publish.graph/workspace/P2/bin/Release/net10.0/publish/P2.dll"), "Publish");
    }

    void Preparation()
    {
        Copy("P2/Code.cs", "Other/Code.cs");
        Write("Other/Other.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup><ItemGroup><ProjectReference Include="../P1/P1.csproj" /></ItemGroup></Project>
            """ + "\n");
        Write(DirectoryTargets, """
            <Project>
              <Target Name="RestoreWalkProbe" BeforeTargets="_GenerateRestoreGraphProjectEntry">
                <Message Importance="high" Text="RESTORE_WALK: $(MSBuildProjectName)" />
              </Target>
              <Target Name="RestoreRootProbe" BeforeTargets="Restore">
                <Message Importance="high" Text="RESTORE_ROOT: $(MSBuildProjectName)" />
                <Error Condition="'$(FailRestore)' == 'true'" Text="Deliberate root failure" />
              </Target>
            </Project>
            """ + "\n");
        WorkerWrite("mappings.json", new { projectDefaults = new { referenceBoundary = true, preparedRestore = true,
            documents = WorkerDocs(DirectoryTargets, "RestoreWalkProbe", "RestoreRootProbe") } });
        Write(BuildFile, """
            load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")
            msbuild_sync(name="sync", projects=["P2/P2.csproj", "Other/Other.csproj"], mappings="mappings.json", package_build=True, resolve_references=True)
            """ + "\n");
        var log = Bazel("run", "//:sync");
        foreach (var message in new[] { "WALK: P0", "WALK: P1", "ROOT: P2", "ROOT: Other" })
            Check(log.Split('\n').Count(l => l.EndsWith("RESTORE_" + message)) == 1, log);
        Check(!Directory.Exists("P0/obj") && !Directory.Exists("Other/bin"), "Restore leaked outputs");
        Bazel("run", "//:sync", "--", "--check");
        var before = WorkerOutputs();
        Append(BuildFile, """
            load(":graph.generated.bzl", "app_graph")
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_binary")
            app_graph(name="graph")
            msbuild_graph_binary(name="app", graph=":graph", project="P2/P2.csproj")
            msbuild_graph_binary(name="other", graph=":graph", project="Other/Other.csproj")
            """ + "\n");
        foreach (var app in new[] { "app", "other" }) WorkerRun(1, name: app, flags: ["--disk_cache=", "--remote_cache="]);
        var mapping = Json("mappings.json");
        mapping["entryProperties"] = new JsonObject { ["Other/Other.csproj"] = new JsonObject { ["FailRestore"] = "true" } };
        Save("mappings.json", mapping);
        Contains(Fails("run", "//:sync"), "Deliberate root failure");
        Check(before == WorkerOutputs(), "Restore failure replaced graph outputs");
    }
}
