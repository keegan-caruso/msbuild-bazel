internal sealed partial class Scenario
{
    public void TraversalPartitions()
    {
        PrepareTraversalContracts();
        PackageSync();
        Contains(Read(GraphDefs), "automatic_partitions = ");
        Append(BuildFile, """
            load(":graph.generated.bzl", "app_graph")
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_binary", "msbuild_graph_output")
            [app_graph(name = target.lower(), target = target, partitions = "auto", split_outputs = True)
             for target in ["Build", "Pack", "Publish"]]
            [app_graph(name = "whole_" + target.lower(), target = target, split_outputs = False)
             for target in ["Build", "Pack", "Publish"]]
            msbuild_graph_output(name="library_package", graph=":pack", path="src/Library/bin/Release/Library.1.0.0.nupkg")
            msbuild_graph_binary(name="app", graph=":build", project="src/App/App.csproj")
            msbuild_graph_binary(name="published", graph=":publish", project="src/App/App.csproj")
            """);
        string[] targets = ["build", "pack", "publish"];
        string trace = Path.Combine(Temp, "traversal-partitions.json");
        void Build(bool edited)
        {
            Bazel(["build", .. targets.Select(name => "//:" + name), "--jobs=2", "--disk_cache=", "--remote_cache=",
                "--output_groups=+workspace,+diagnostics", "--execution_log_json_file=" + trace]);
            var actions = Actions(trace).Where(action => (string?)action["mnemonic"] == "MSBuildGraph" &&
                (bool?)action["cacheHit"] != true).ToArray();
            foreach (string name in targets)
            {
                var owners = actions.Where(action => action["targetLabel"]!.ToString().Contains(":" + name + "__auto_")).ToArray();
                Check(owners.Length == (edited ? 1 : 3), $"Unexpected {name} partitions: " +
                    string.Join(",", actions.Select(action => action["targetLabel"])));
                if (edited)
                    Check(owners.Single()["inputs"]!.AsArray().Any(file => (string?)file!["path"] == "src/App/Code.cs"),
                        "Expected only the edited app to rebuild");
            }
        }
        Build(false);
        Bazel(["build", "//:library_package", .. targets.Select(name => "//:whole_" + name), "--jobs=2"]);
        foreach (string name in targets)
            MatchTree(name + ".graph/workspace", "whole_" + name + ".graph/workspace");
        WorkerRun(1, flags: ["--jobs=1"]);
        WorkerRun(1, name: "published", flags: ["--jobs=1"]);
        Write("src/App/Code.cs", "System.Console.WriteLine(Library.Value() + 2);");
        Build(true);
        WorkerRun(3, name: "published", flags: ["--jobs=1"]);
    }
}
