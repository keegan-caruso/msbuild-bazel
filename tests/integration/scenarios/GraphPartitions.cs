internal sealed partial class Scenario
{
    private const string LeftProject = "Left/Left.csproj", RightProject = "Right/Right.csproj", LeafProject = "Leaf/Leaf.csproj";
    private const string LeafCode = "Leaf/Code.cs", LeftCode = "Left/Code.cs";
    private const string PartitionTargets = """
        load(":graph.generated.bzl", "app_graph")
        load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_layout", "msbuild_graph_output")
        app_graph(name="whole", split_outputs=True)
        msbuild_graph_layout(name="control", graph=":whole", project="App/App.csproj")
        msbuild_graph_layout(name="delivery", graph=":grouped", project="App/App.csproj")

        """;

    private static void MatchTree(string actual, string control, string root = "bazel-bin")
    {
        var files = FileHashes(Path.Combine(root, actual)).ToArray();
        Check(files.Length > 0 && files.SequenceEqual(FileHashes(Path.Combine(root, control))), actual + " disagrees with " + control);
    }

    private static void VerifyDelivery(int expected, string root = "bazel-bin")
    {
        MatchTree("delivery.layout", "control.layout", root);
        Check(Run(HostDotnet, Path.Combine(root, "delivery.layout/App.dll")).Trim() == expected.ToString(), "Wrong delivery output");
    }

    private void IndependentRestore()
    {
        Diamond();
        WorkerProperty(AppProject, "<UseAppHost>false</UseAppHost>");
        Write("payload.txt", "declared data");
        Append("App/Code.cs", """
            if (args.Length > 0 && args[0] == "probe")
            {
                const string file = "data/space ' $value.txt";
                foreach (var root in new[] { System.Environment.CurrentDirectory, System.AppContext.BaseDirectory })
                    if (System.IO.File.ReadAllText(System.IO.Path.Combine(root, file)) != "declared data")
                        throw new System.Exception(root);
                System.Console.WriteLine("RUNFILES_DATA_OK");
            }
            """);
        const string other = "src/Other/Other.csproj", sibling = "src/Sibling/Sibling.csproj";
        Copy(LeafProject, other);
        Copy(LeafProject, sibling);
        Write("src/Other/Code.cs", "public class Other {}");
        Write("src/Sibling/Code.cs", "public class Sibling : Generated {}");
        Write(Scratch + "/Producer.cs", "public class Generated {}");
        WorkerWrite(Scratch + "/inputs.json", new
        {
            Inputs = new[] { new { Path = "src/Sibling/Mapped.cs", Label = ":producer", Runfile = "Producer.cs" } },
            Packages = Array.Empty<string>()
        });
        Write(BuildFile, """
            load(":graph.generated.bzl", "app_graph")
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_binary", "msbuild_graph_test")
            genrule(name="producer", outs=["Producer.cs"], cmd="echo 'public class Generated {}' > $@")
            msbuild_graph_binary(name="auto", graph=":parts", project="App/App.csproj")
            msbuild_graph_binary(name="data_app", graph=":parts", project="App/App.csproj", data_paths={"payload.txt":"data/space ' $value.txt"})
            msbuild_graph_binary(name="copy", graph=":parts", project="App/App.csproj", native_runfiles=False)
            msbuild_graph_test(name="smoke", graph=":parts", project="App/App.csproj")
            app_graph(name="whole", split_outputs=True)
            app_graph(name="parts", partitions={"app":["App/App.csproj","Left/Left.csproj","Right/Right.csproj","Leaf/Leaf.csproj"],"other":["src/Other/Other.csproj","src/Sibling/Sibling.csproj"]}, share_restore=True, linux_stable_paths=False)
            """);
        void Build(string row, params string[] groups)
        {
            Run(HostDotnet, SyncArguments(AppProject, other, sibling, "--inputs", Scratch + "/inputs.json", "--runfiles", Scratch));
            string trace = Scratch + "/" + row + ".json";
            Bazel("build", "//:parts", "//:whole", "//:auto", "//:data_app", "//:copy", "//:smoke", "--output_groups=+diagnostics,+workspace", "--execution_log_json_file=" + trace);
            var nested = Json("bazel-bin/parts__other.graph/report.json");
            Check((int?)nested["sandboxInputCount"] > 0, nested.ToString());
            MatchTree("parts.graph/workspace", "whole.graph/workspace");
            foreach (string layout in new[] { "auto.app", "smoke.app" })
            {
                Check(new FileInfo($"bazel-bin/{layout}/Leaf.dll").LinkTarget != null, layout);
                MatchTree(layout, "copy.runtime");
            }
            var actions = Actions(trace).Where(a => (bool?)a["cacheHit"] != true);
            foreach (var (mnemonic, suffix) in new[] { ("MSBuildGraphRestore", "__restore"), ("MSBuildGraph", "") })
            {
                var executed = actions.Where(a => (string?)a["mnemonic"] == mnemonic).Select(a => a["targetLabel"]!.ToString().Split(':').Last()).ToHashSet();
                var expected = groups.Select(g => "parts__" + g + suffix).ToHashSet();
                if (suffix == "") expected.Add("whole");
                Check(executed.SetEquals(expected), $"{row} {mnemonic} {string.Join(',', executed)}");
            }
        }
        Build("seed", "app", "other");
        var launcher = Path.GetFullPath("bazel-bin/data_app");
        var tree = launcher + ".runfiles";
        var directory = Launch(launcher, "probe");
        directory.Environment["RUNFILES_DIR"] = tree;
        Contains(Complete(directory), "RUNFILES_DATA_OK");
        var manifest = Launch(launcher, "probe");
        manifest.Environment["RUNFILES_MANIFEST_ONLY"] = "1";
        manifest.Environment["RUNFILES_MANIFEST_FILE"] = tree + "_manifest";
        Contains(Complete(manifest), "RUNFILES_DATA_OK");
        WorkerNode(other, "<!-- edit -->");
        Build("definition", "other");
    }

    private void StaticRestore()
    {
        // Only the 32-project app closure qualifies for static Restore. Left sees 30.
        string root = Path.Combine(runfiles, "tests/suites");
        var app = Json(Path.Combine(root, "grouped__app.graph/report.json"));
        var left = Json(Path.Combine(root, "grouped__left.graph/report.json"));
        Check((int)app["operations"]!["staticGraphRestore"]!["calls"]! == 1 &&
              (int)app["operations"]!["externalProjectLoad"]!["calls"]! == 30 &&
              (int)app["compilerTasks"]! == 2, app.ToString());
        Check((int)left["operations"]!["restoreEntry"]!["calls"]! == 1 &&
              (int)left["operations"]!["externalProjectLoad"]!["calls"]! == 29, left.ToString());
        VerifyDelivery(2, root);
    }

    private void PartitionChecks(string probe)
    {
        bool deep = probe == "graph_deep", shared = probe != "graph_partitions", references = deep || probe == "graph_reference_inputs";
        const string inner = "Inner/Code.cs", outer = "Outer/Code.cs";
        Diamond();
        if (deep)
        {
            Delete("Right");
            Directory.Move("Left", "Inner");
            File.Move("Inner/Left.csproj", "Inner/Inner.csproj");
            Replace(inner, "class Left", "class Inner");
            Append(inner, "\npublic class InnerPayload {}\n");
            Write("Outer/Outer.csproj", SdkProject(items: """<ItemGroup><ProjectReference Include="../Inner/Inner.csproj"/></ItemGroup>"""));
            Write(outer, "public static class Outer { public static int Value() => Inner.Value(); }");
            Write(AppProject, SdkProject(Exe, """<ItemGroup><ProjectReference Include="../Outer/Outer.csproj"/></ItemGroup>"""));
            Write("App/Code.cs", "System.Console.WriteLine(Outer.Value());");
        }
        if (references)
        {
            object Boundary(params string[] deps) => new
            {
                referenceBoundary = true, compilerReferencesComplete = true,
                compilerReferences = deps.ToDictionary(p => $"{p}/{p}.csproj", p => $"{p}/obj/Release/net11.0/ref/{p}.dll")
            };
            var projects = new Dictionary<string, object> { [AppProject] = deep ? Boundary("Outer") : Boundary("Left", "Right") };
            if (deep) projects["Outer/Outer.csproj"] = Boundary("Inner");
            WorkerWrite("mappings.json", new
            {
                projectDefaults = new { properties = new { DisableTransitiveProjectReferences = "true" } }, projects
            });
            WorkerProperty(LeafProject, "<GenerateAssemblyFileVersionAttribute>false</GenerateAssemblyFileVersionAttribute>");
            Write(LeafCode, "[assembly: System.Reflection.AssemblyFileVersion(\"1.0.0.0\")]\n" + Read(LeafCode) + "\npublic class Payload {}\n");
        }
        void Sync() => Run(HostDotnet, SyncArguments([AppProject, .. references ? new[] { "--mappings", "mappings.json" } : []]));
        Sync();
        Dictionary<string, string[]> groups = deep
            ? new() { ["app"] = [AppProject], ["outer"] = ["Outer/Outer.csproj"], ["inner"] = ["Inner/Inner.csproj"], ["leaf"] = [LeafProject] }
            : new() { ["app"] = [AppProject], ["middle"] = [LeftProject, RightProject], ["shared"] = [LeafProject] };
        void Declare(Dictionary<string, string[]> partitions, string options = "")
        {
            if (shared) options += "share_restore=True, linux_stable_paths=False";
            Write(BuildFile, PartitionTargets + $"""
                app_graph(name="grouped", partitions={JsonSerializer.Serialize(partitions)}, profile_build=True, {options})
                msbuild_graph_output(name="api", graph=":grouped", project="Leaf/Leaf.csproj", artifact="reference")
                """);
        }
        void Build(string row, int expected, params string[] changed)
        {
            string trace = Scratch + "/" + row + ".json";
            Bazel("build", "//:grouped", "//:whole", "//:delivery", "//:control", "//:api", "--output_groups=+diagnostics,+workspace",
                "--execution_log_json_file=" + trace);
            VerifyDelivery(expected);
            MatchTree("grouped.graph/workspace", "whole.graph/workspace");
            var actual = new List<string>();
            int restores = 0;
            foreach (var record in Actions(trace).Where(r => (bool?)r["cacheHit"] != true))
            {
                var inputs = record["inputs"]?.AsArray().Select(i => i!["path"]!.ToString()).ToArray() ?? [];
                switch ((string?)record["mnemonic"])
                {
                    case "MSBuildGraphRestore":
                        restores++;
                        Check(!inputs.Any(i => i.EndsWith(".cs", StringComparison.Ordinal)), "Compiler input reached Restore");
                        continue;
                    case "MSBuildSdkDigest": throw new InvalidDataException("Unexpected SDK digest");
                    case "MSBuildGraph": break;
                    default: continue;
                }
                string target = record["listedOutputs"]![0]!.ToString().Split(".graph/")[0].Split('/').Last();
                if (target == "whole") continue;
                Check(target.StartsWith("grouped__", StringComparison.Ordinal), target);
                string group = target["grouped__".Length..];
                var report = Json($"bazel-bin/{target}.graph/report.json");
                var operations = report["operations"]!;
                int tasks = (int)report["compilerTasks"]!;
                actual.Add(group + ":" + tasks);
                Check(operations["sdkHash"] == null && (bool)report["partitionRestore"]! == shared &&
                      (long)report["runnerAllocatedBytes"]! > 0 && (tasks == 0 || (double)report["compilerSeconds"]! > 0), report.ToString());
                if (shared && group == "shared")
                {
                    var assets = inputs.Where(p => p.Contains("_partition_restore.restore/")).ToArray();
                    Check(assets.Length > 0 && assets.All(p => p.Contains("/Leaf/obj/")), "Shared assets");
                }
                if (shared)
                    Check((int)report["evaluatedProjects"]! == tasks && (bool)report["ownedOnly"]! == (report["externalProjects"]?.AsArray().Count > 0), report.ToString());
                if (references && group == "app")
                {
                    string[] dependencies = deep ? ["outer", "inner", "leaf"] : ["middle"];
                    var refs = inputs.Where(path => dependencies.Any(p => path.Contains("grouped__" + p + ".graph/"))).ToArray();
                    foreach (string p in deep ? new[] { "outer", "inner" } : ["middle"])
                        Check(refs.Any(i => i.Contains($"grouped__{p}.graph/references/")), p + " reference missing");
                    Check(refs.All(i => i.Contains("/references/") || i.Contains("/ref/")), "Unexpected compiler input");
                }
                if (!shared && row == "seed" && group == "middle" && !Windows)
                    Check((int)operations["batchRestore"]!["calls"]! == 1 && operations["restoreEntry"] == null &&
                          (int)operations["partitionProjectLoad"]!["calls"]! == 2 && (int)operations["externalProjectLoad"]!["calls"]! == 1, operations.ToString());
            }
            Check(restores == (shared && row is "seed" or "definition" ? 1 : 0), $"{row}: {restores} restores");
            Check(actual.Order().SequenceEqual(changed.Order()), $"{row}: expected {string.Join(',', changed)}, got {string.Join(',', actual)}");
        }
        Declare(groups);
        string[] all = [.. groups.Select(g => $"{g.Key}:{g.Value.Length}")];
        Build("seed", deep ? 1 : 2, all);
        if (deep)
        {
            Replace(LeafCode, "class Payload {}", "class Payload { public int X; }");
            Build("private-leaf-api", 1, "leaf:1", "inner:1");
            Replace(inner, "class InnerPayload {}", "class InnerPayload { public int Z; }");
            Build("private-inner-api", 1, "inner:1", "outer:1");
            Replace(LeafCode, "1.0.0.0", "2.3.4.5");
            Build("leaf-file-version", 1, all);
            Replace(inner, "{ public static", "{ public static Payload GetLeaf() => null; public static");
            Replace(outer, "{ public static", "{ public static InnerPayload GetInner() => null; public static");
            Build("expose-transitive", 1, "inner:1", "outer:1", "app:1");
            Replace(LeafCode, "int X", "int Y");
            Build("exposed-leaf-api", 1, all);
            Write(inner, "public static class Inner { public static int Value() => 7; }\npublic class InnerPayload { public int Z; }\n");
            Build("removed-leaf", 7, "inner:1", "outer:1", "app:1");
            return;
        }
        if (references)
        {
            Replace(LeafCode, "class Payload {}", "class Payload { public int X; }");
            Build("private-leaf-api", 2, "shared:1", "middle:2");
            Replace(LeafCode, "1.0.0.0", "2.3.4.5");
            Build("leaf-file-version", 2, all);
            string original = Read(LeftCode);
            Replace(LeftCode, "{ public", "{ public static Payload Get() => null; public");
            Build("expose-leaf", 2, "middle:2", "app:1");
            Replace(LeafCode, "int X", "int Y");
            Build("public-leaf-api", 2, all);
            Write(LeftCode, original);
            Build("hide-leaf", 2, "middle:2", "app:1");
            Replace(LeftCode, "=> Leaf.Value()", "=> 1 + Leaf.Value()");
            Build("middle-body", 3, "middle:2");
            Replace(LeftCode, "{ public", "{ public const int NewValue = 42; public");
            Build("middle-api", 3, "middle:2", "app:1");
            foreach (string file in new[] { LeftCode, "Right/Code.cs" }) Replace(file, "Leaf.Value()", "2");
            Build("removed-dependency", 5, "middle:2", "app:1");
            WorkerNode(AppProject, "<!-- entry only -->");
            Sync();
            Build("definition", 5, "app:1");
            return;
        }
        Declare(new() { ["shared"] = [LeafProject], ["middle"] = [RightProject, LeftProject], ["app"] = [AppProject] });
        Build("reordered", 2);
        Replace(LeafCode, "=> 1", "=> 2");
        Build("leaf", 4, "shared:1");
        Replace(LeafCode, "{ public", "{ public const int NewValue = 42; public");
        Build("api", 4, all);
        Declare(new() { ["app"] = [LeftProject, AppProject], ["middle"] = [RightProject], ["shared"] = [LeafProject] });
        Build("regroup", 4, "app:2", "middle:1");
        Check(Json("bazel-bin/grouped__app.contract.json")["Entries"]!.Deserialize<string[]>()!.SequenceEqual([AppProject]), "Wrong entry selection");
        if (shared)
        {
            WorkerNode(LeafProject, "<!-- definition edit -->");
            Sync();
            Build("definition", 4, "app:2", "middle:1", "shared:1");
            return;
        }
        void Reject(Dictionary<string, string[]> parts, string message, string options = "")
        {
            Declare(parts, options);
            Contains(Fails("build", "//:grouped", "--nobuild"), message);
        }
        Reject([], "partitions must map");
        Reject(new(groups) { ["bad"] = [] }, "nonempty project list");
        Reject(new(groups) { ["bad"] = [AppProject] }, "Duplicate partition ownership");
        Reject(new(groups) { ["bad"] = ["Absent.csproj"] }, "Unknown synchronized project");
        Reject(new(groups) { ["middle"] = [LeftProject] }, "Missing partition ownership");
        Reject(new() { ["outer"] = [AppProject, LeafProject], ["middle"] = [LeftProject, RightProject] }, "cycle in dependency graph");
        Reject(groups, "cannot be combined", "entry_projects=[\"App/App.csproj\"]");
        Reject(groups, "require Build", "target=\"Pack\"");
    }
}
