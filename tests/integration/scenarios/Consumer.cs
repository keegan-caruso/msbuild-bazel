internal sealed partial class Scenario
{
    private void DesignTime()
    {
        string workspace = Path.Combine(runfiles, "tests/suites/editor_build.graph/workspace");
        string report = Path.Combine(runfiles, "tests/suites/editor_build.graph/report.json");
        var projects = Json(report)["projects"]!.AsArray().Select(p => p!).ToArray();
        Check(projects.Length == 3, "Expected three editor projects");
        var outputs = projects.SelectMany(p => new[] { p["targetPath"]!.ToString(), p["targetRefPath"]!.ToString() }).ToHashSet();
        string sdk = Path.GetDirectoryName(Path.GetFullPath(Env("INTEGRATION_HOST"), runfiles))!;
        foreach (var project in projects)
        {
            string directory = Path.GetDirectoryName(project["project"]!.ToString())!;
            foreach (var source in project["compile"]!.AsArray())
                Check(File.Exists(Path.Combine(workspace, directory, source!.ToString())), $"Missing {source}");
            foreach (var reference in project["references"]!.AsArray().Select(r => r!.ToString()))
                Check(outputs.Contains(reference) || File.Exists(reference.Replace("{workspace}", workspace).Replace("{sdk}", sdk)), reference);
        }
        var app = projects.Single(p => p["project"]!.ToString() == "App/App.csproj");
        Check(app["compile"]!.AsArray().Any(p => p!.ToString() == "Added.cs"), "Missing edited source");
        Check(app["defineConstants"]!.ToString().Split(';').Contains("EDITED_SYMBOL"), "Missing editor symbol");
        Check(!Directory.EnumerateFiles(workspace, "*.dll", SearchOption.AllDirectories).Any(), "Editor request compiled an assembly");
        Check(!Read(report).Replace('\\', '/').Contains("/.editorconfig", StringComparison.Ordinal), "Leaked ancestor config");
    }

    public void VisualBasic()
    {
        string[] options = ["--remote_cache=" + Env("SDK_CACHE_URL"), "--disk_cache=" + Scratch + "/action-cache",
            "--remote_upload_local_results=false", "--jobs=2"];
        string Log(string name) => $"--execution_log_json_file={Temp}/{name}.json";
        void App(string stage, int value, params string[] extra)
        {
            string result = Bazel(["run", "//:app", .. options, .. extra]);
            File.WriteAllText(Path.Combine(Temp, stage + ".log"), result);
            Contains(result, $"VB:{value}");
        }

        Copy("BUILD.bazel.in", BuildFile);
        Bazel(["run", "//:sync", .. options, Log("sync.execution")]);
        Append(BuildFile, Read("sync.bzl.txt"));
        Bazel(["run", "//:sync_auto", .. options]);
        Append(BuildFile, Read("targets.bzl.txt"));
        App("seed", 1);
        Replace("Library/Code.vb", "Return 1", "Return 2");
        App("body", 2);
        Bazel(["run", "//:sync_auto", .. options, "--", "--check"]);
        Bazel(["test", "//:test", .. options, "--test_output=errors"]);
        Reset();
        App("independent-recovery", 2, Log("independent-recovery"));
        Replace("Library/Code.vb", "Return 2", "Return 3");
        App("recovered-edit", 3);
    }

    private void ContractMembership()
    {
        WindowsSdk();
        const string program = "App/Program.cs";
        void App(string? expected = null, int sync = 1)
        {
            var trace = Trace(Path.Combine(Scratch, "step-execution.json"), ["run", "//:app", .. CacheFlags()]);
            if (expected != null) Contains(trace.Output, expected);
            trace.Expect(("MSBuildSyncPrepare", sync), ("MSBuildGraph", 1));
        }
        Bazel("query", "set(@dotnet//:sdk_win_x64 @dotnet//:runtime_win_x64)");
        App(Greeting);
        Bazel("test", "//:tests", "--test_output=errors");
        Write(program, "System.Console.WriteLine(\"updated app body\");\n");
        App("updated app body", sync: 0);
        Write("Library/Auto.cs", "public class Auto { public const string Value = \"auto source\"; }\n");
        Write(program, "System.Console.WriteLine(Auto.Value);\n");
        App("auto source");
        foreach (var path in new[] { Contract, GraphDefs }) Check(!File.Exists(path), $"Unexpected {path}");
        Delete("Library/Auto.cs");
        Write(program, "return 0;\n");
        App();
        var project = Read(LibraryProject);
        Write(LibraryProject, project.Replace("</Project>",
            "  <Target Name=\"ReadSource\" BeforeTargets=\"Build\"><ReadLinesFromFile File=\"Message.cs\" /></Target>\n</Project>"));
        Contains(Fails("build", "//:contract"), "Compile membership requires plain C# SDK projects");
        Write(LibraryProject, project);
    }

    public void SourceGlobs()
    {
        ContractMembership();
        void Workspace(bool graph = false, bool library = false)
        {
            const string app = "name = \"app\", project = \"App/App.csproj\", tests = [\"Tests/Tests.csproj\"], mappings = \"sources.json\"";
            const string lib = """name = "lib", project = "Library/Library.csproj", library = True, tests = ["Tests/Tests.csproj", "App/App.csproj"]""";
            Write(BuildFile, "load(\"@rules_msbuild//msbuild:defs.bzl\", \"msbuild_workspace\")\n" +
                (graph ? "load(\":graph.generated.bzl\", \"app_graph\")\n" : "") +
                "exports_files([\"global.json\"])\nmsbuild_workspace(" + (library ? lib : app) + (graph ? ", graph = app_graph" : "") + ")\n");
        }

        const string folder = "Library/LongDirectoryPrefix/";
        const string stale = "Source glob membership changed; rerun sync";
        void Resync()
        {
            Contains(Fails("build", "//:graph"), stale);
            Bazel("run", "//:sync");
        }
        void App(int value)
        {
            string result = BazelStdout("run", "//:app");
            Contains(result, Greeting);
            Check(result.Split('\n', StringSplitOptions.TrimEntries).Contains(value.ToString()), result);
        }

        for (int i = 0; i < 40; ++i)
            Write($"{folder}Source{i:00}.cs", $"public class Source{i:00} {{ public static int Value() => 0; }}\n");
        Write("App/Program.cs", $$"""
            using Hello;
            System.Console.WriteLine(Message.Text());
            System.Console.WriteLine(Source00.Value());
            return Message.Text() == "{{Greeting}}" ? 0 : 1;
            """);
        foreach (var dir in new[] { "bin", "obj" }) Write($"Library/{dir}/Ignore.cs", "not C#");
        Workspace();
        Write("sources.json", """{"projects":{"Library/Library.csproj":{"compileGlobs":["Library/*.cs"]}}}""" + "\n");
        WorkerSync();
        Workspace(graph: true);
        Contains(Read(GraphDefs), $"\"{folder}*.cs\"");
        Bazel("run", "//:sync", "--", "--check");
        App(0);
        Replace(folder + "Source00.cs", "=> 0", "=> 1");
        App(1);
        Write(folder + "Extra.cs", "public class Extra {}");
        Resync();
        App(1);
        File.Move(folder + "Extra.cs", folder + "Renamed.cs");
        Resync();
        Delete(folder + "Renamed.cs");
        Resync();
        const string program = "App/Program.cs";
        var original = Read(program);
        Write("Library/Added.cs", "public class Added { public const string Value = \"new source\"; }\n");
        Write(program, "System.Console.WriteLine(Added.Value);\n");
        Contains(Bazel("run", "//:app"), "new source");
        Bazel("test", "//:tests", "--test_output=errors");
        Bazel("build", "//:publish");
        Check(File.Exists("bazel-bin/publish.layout/App.dll"), "Missing published App.dll");
        Delete("Library/Added.cs");
        Bazel("run", "//:sync", "--", "--check");
        Write("App/Explicit.cs", "public class Explicit {}\n");
        string error = Fails("run", "//:sync", "--", "--check");
        Contains(error, "Added App/Explicit.cs");
        Contains(error, "bazel run //:sync");
        Delete("App/Explicit.cs");
        Write(program, original);

        // Consume the generated graph from a second module, without build products.
        const string external = "../external-globs/";
        Delete("Library/bin", "Library/obj");
        foreach (var path in new[] { "App", "Library", "Tests", "Directory.Build.props", "NuGet.Config", "global.json", GraphDefs, Contract })
            if (Directory.Exists(path) || File.Exists(path)) Copy(path, external + path);
        Write(external + "MODULE.bazel", "module(name=\"external_globs\")\nbazel_dep(name=\"rules_msbuild\",version=\"0.0.0\")\n");
        Write(external + "Sources/Value.cs", "public class Value {}");
        Write(external + BuildFile, """
            load("@rules_msbuild//msbuild:sync.bzl","sync_source_globs")
            load(":graph.generated.bzl","app_graph")
            sync_source_globs(name="sources",globs={"Sources/*.cs":["Value.cs"]})
            app_graph(name="graph")
            exports_files(["Sources/Value.cs"])
            """);
        Append("MODULE.bazel", "\nbazel_dep(name=\"external_globs\",version=\"0.0.0\")\nlocal_path_override(module_name=\"external_globs\",path=\"../external-globs\")\n");
        Bazel("build", "@external_globs//:sources", "@external_globs//:graph");
        Append(BuildFile, """

            load("@rules_msbuild//msbuild:defs.bzl","msbuild_graph")
            msbuild_graph(name="foreign_sources",runner=":graph_runner",contract="graph.generated.json",srcs=["@external_globs//:Sources/Value.cs"])
            """);
        Contains(Fails("build", "//:foreign_sources"), "Graph sources from other repositories require input_paths");
        Write(external + "Sources/Added.cs", "public class Added {}");
        Contains(Fails("build", "@external_globs//:sources"), stale);

        Write(program, "return 0;\n");
        Workspace(graph: true, library: true);
        WorkerSync();
        Bazel("build", "//:lib");
        Check(File.Exists("bazel-bin/lib.layout/Library.dll"), "Missing built Library.dll");
        Bazel("test", "//:tests", "--test_output=errors");
    }
}
