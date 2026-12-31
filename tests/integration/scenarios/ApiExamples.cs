internal sealed partial class Scenario
{
    private void ApiExamples()
    {
        WindowsSdk();
        // Exercise the actual BUILD snippets in an independent quickstart consumer.
        string Example(string page, string rule) => Read(Path.Combine(runfiles, "docs", page)).ReplaceLineEndings("\n")
            .Split("```starlark\n").Skip(1).Select(block => block.Split("```")[0])
            .Single(block => block.Contains("\n" + rule + "("));

        void RunApp(string expected, int syncs)
        {
            string log = Path.Combine(Scratch, "example-actions.json");
            Contains(BazelStdout("run", "//:app", "--disk_cache=", "--remote_cache=", "--execution_log_json_file=" + log), expected);
            var actions = Actions(log).Select(action => (string?)action["mnemonic"]).ToArray();
            Check(actions.Count(name => name == "MSBuildSyncPrepare") == syncs &&
                actions.Count(name => name == "MSBuildGraph") == 1 && !actions.Contains("MSBuildGraphRestore"),
                $"Expected {syncs} Sync actions and one Build with inline Restore, saw {string.Join(", ", actions)}");
        }

        Write(BuildFile, Example("getting-started.md", "msbuild_contract"));
        RunApp(Greeting, 1);
        Replace("App/Program.cs", "Console.WriteLine(Message.Text());", """Console.WriteLine("Updated");""");
        RunApp("Updated", 0);
        Check(!File.Exists(Contract) && !File.Exists(GraphDefs), "Build-time contract published workspace files");

        Append(BuildFile, """

            msbuild_graph(name = "forced", contract = ":contract", cache_restore = True)
            msbuild_graph(name = "split", contract = ":contract", split_outputs = True)
            """);
        Contains(Fails("build", "//:forced"), OperatingSystem.IsWindows()
            ? "cache_restore requires ordinary POSIX partitions with plain synchronized SDK projects"
            : "cache_restore requires a partition plan");
        Contains(Fails("build", "//:split"), "split_outputs requires Build with configured project_outputs");

        var workspace = Example("reference.md", "msbuild_workspace");
        Replace("Tests/Program.cs", "return 0;", """return System.IO.Path.GetFileName(Environment.CurrentDirectory) == "work" ? 0 : 2;""");
        Write(BuildFile, workspace.Replace("load(\":graph.generated.bzl\", \"app_graph\")\n", "")
            .Replace("    graph = app_graph,\n", ""));
        Bazel("run", "//:sync");
        Write(BuildFile, workspace);
        Bazel("run", "//:sync", "--", "--check");
        Bazel("build", "//:workspace", "//:lib", "//:app_publish");
        Check(File.Exists("bazel-bin/lib.layout/Library.dll") && File.Exists("bazel-bin/app_publish.layout/App.dll"),
            "Missing documented library or publish layout");
        Contains(BazelStdout("run", "//:app"), "Updated");
        Bazel("test", "//:tests", "--test_output=errors");
        Contains(BazelStdout("query", "tests(//:tests)"), "//:unit");
    }
}
