internal sealed partial class Scenario
{
    private static void Diamond()
    {
        foreach (var (name, dependencies) in new[] { ("Leaf", Array.Empty<string>()), ("Left", new[] { "Leaf" }),
            ("Right", new[] { "Leaf" }), ("App", new[] { "Left", "Right" }) })
        {
            string references = string.Concat(dependencies.Select(d => $"<ProjectReference Include=\"../{d}/{d}.csproj\" />"));
            Write($"{name}/{name}.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>{(name == "App" ? "Exe" : "Library")}</OutputType></PropertyGroup><ItemGroup>{references}</ItemGroup></Project>");
            string expression = dependencies.Length == 0 ? "1" : string.Join(" + ", dependencies.Select(d => d + ".Value()"));
            Write($"{name}/Code.cs", name == "App" ? $"System.Console.WriteLine({expression});" :
                $"public static class {name} {{ public static int Value() => {expression}; }}");
        }
        Delete("App/Program.cs");
    }

    private void ExternalProjects()
    {
        Diamond();
        const string authored = """
            load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")
            msbuild_sync(name="sync",projects=["App/App.csproj"],mappings="mappings.json")

            """;
        const string graphs = """
            load(":graph.generated.bzl", "app_graph")
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_layout")
            app_graph(name="whole",split_outputs=True)
            app_graph(name="leaf",split_outputs=True,entry_projects=["Leaf/Leaf.csproj"])
            app_graph(name="left",split_outputs=True,entry_projects=["Left/Left.csproj"],external_projects=[":leaf"])
            app_graph(name="right",split_outputs=True,entry_projects=["Right/Right.csproj"],external_projects=[":leaf"])
            app_graph(name="top",split_outputs=True,entry_projects=["App/App.csproj"],external_projects=[":left",":right"])
            msbuild_graph_layout(name="control",graph=":whole",project="App/App.csproj")
            msbuild_graph_layout(name="delivery",graph=":top",project="App/App.csproj")

            """;
        void Sync(bool disableTransitive = false)
        {
            WorkerWrite("mappings.json", new { projectDefaults = new { properties = disableTransitive ?
                new Dictionary<string, string> { ["DisableTransitiveProjectReferences"] = "true" } : [] } });
            Write(BuildFile, authored);
            Bazel("run", "//:sync");
            Append(BuildFile, graphs);
        }
        void Build(string name, int expected, params string[] changed)
        {
            string trace = Path.Combine(Temp, "external-" + name + ".json");
            Bazel("build", "//:leaf", "//:left", "//:right", "//:top", "//:delivery", "//:control",
                "--output_groups=+diagnostics", "--execution_log_json_file=" + trace);
            Check(FileHashes("bazel-bin/control.layout").SequenceEqual(FileHashes("bazel-bin/delivery.layout")), name + " layout parity");
            Check(Run(Path.GetFullPath(Env("INTEGRATION_HOST"), runfiles), "bazel-bin/delivery.layout/App.dll").Trim() == expected.ToString(), name);
            var actions = new HashSet<string>();
            foreach (var record in Actions(trace).Where(a => (string?)a["mnemonic"] == "MSBuildGraph" && (bool?)a["cacheHit"] != true))
            {
                string graph = record["listedOutputs"]![0]!.ToString().Split(".graph/")[0].Split('/').Last();
                if (graph == "whole") continue;
                actions.Add(graph);
                if (graph == "leaf") continue;
                Check((int?)Json($"bazel-bin/{graph}.graph/report.json")["compilerTasks"] == 1, name + " compiler count");
                Check(!record["inputs"]!.AsArray().Any(i => i!["path"]!.ToString().EndsWith("Leaf/Code.cs", StringComparison.Ordinal)), name + " leaked leaf source");
            }
            Check(actions.SetEquals(changed), name + ": " + string.Join(',', actions));
        }
        string[] all = ["leaf", "left", "right", "top"];
        Sync();
        Build("seed", 2, all);
        Replace("Leaf/Code.cs", "=> 1", "=> 2");
        Build("body", 4, "leaf");
        Replace("Leaf/Code.cs", "{ public", "{ public const int NewValue = 42; public");
        Build("api", 4, all);
        Sync(disableTransitive: true);
        Build("nontransitive", 4, all);
        Replace("Leaf/Leaf.csproj", "</PropertyGroup>", "<ProduceReferenceAssembly>false</ProduceReferenceAssembly></PropertyGroup>");
        Sync();
        Build("implementation", 4, all);
        Replace("Leaf/Code.cs", "=> 2", "=> 3");
        Build("implementation-edit", 6, all);
    }
}
