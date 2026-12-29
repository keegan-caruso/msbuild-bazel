internal sealed partial class Scenario
{
    private void DesignTime()
    {
        if (OperatingSystem.IsWindows())
            Replace(ModuleFile, "global_json = ", $"platforms = [\"{Rid}\"], global_json = ");
        string ancestor = Path.Combine(Scratch, ".editorconfig");
        Write(ancestor, "[*.cs]\ndotnet_diagnostic.IDE0055.severity = error\n");
        Write("Directory.Build.props", "<Project><PropertyGroup><DefineConstants>$(DefineConstants);EDITED_SYMBOL</DefineConstants></PropertyGroup></Project>");
        Write("Base/Base.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""");
        Write("Base/Code.cs", "public class Base {}");
        Replace("Library/Library.csproj", "</Project>", """<ItemGroup><ProjectReference Include="../Base/Base.csproj" /></ItemGroup></Project>""");
        Write("App/Program.cs", "this is incomplete editor source !!!");
        Write("App/Added.cs", "class Added {}");
        Write(BuildFile, """
            load("@rules_msbuild//msbuild:sync.bzl","msbuild_sync")
            msbuild_sync(name="sync",projects=["App/App.csproj"])

            """);
        Bazel("run", "//:sync");
        Append(BuildFile, """
            load(":graph.generated.bzl","app_graph")
            app_graph(name="graph",target="DesignTimeBuild")
            """);
        Bazel("build", "//:graph");
        var projects = Json(GraphReport)["projects"]!.AsArray().Select(p => p!).ToArray();
        Check(projects.Length == 3, "Expected three editor projects");
        var outputs = projects.SelectMany(p => new[] { p["targetPath"]!.ToString(), p["targetRefPath"]!.ToString() }).ToHashSet();
        string sdk = Path.GetDirectoryName(Path.GetFullPath(Env("INTEGRATION_HOST"), runfiles))!;
        foreach (var project in projects)
        {
            string directory = Path.GetDirectoryName(project["project"]!.ToString())!;
            foreach (var source in project["compile"]!.AsArray())
                Check(File.Exists(Path.Combine(GraphWorkspace, directory, source!.ToString())), $"Missing {source}");
            foreach (var reference in project["references"]!.AsArray().Select(r => r!.ToString()))
                Check(outputs.Contains(reference) || File.Exists(reference.Replace("{workspace}", GraphWorkspace).Replace("{sdk}", sdk)), reference);
        }
        var app = projects.Single(p => p["project"]!.ToString() == "App/App.csproj");
        Check(app["compile"]!.AsArray().Any(p => p!.ToString() == "Added.cs"), "Missing edited source");
        Check(app["defineConstants"]!.ToString().Split(';').Contains("EDITED_SYMBOL"), "Missing editor symbol");
        Check(!Directory.EnumerateFiles(GraphWorkspace, "*.dll", SearchOption.AllDirectories).Any(), "Editor request compiled an assembly");
        Check(!Read(GraphReport).Contains(ancestor) && !Read(GraphReport).Contains(JsonSerializer.Serialize(ancestor)), "Leaked ancestor config");
    }

    private void VisualBasic()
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

    private void SourceGlobs()
    {
        const string folder = "Library/LongDirectoryPrefix/";
        const string stale = "Source glob membership changed; rerun sync";
        const string greeting = "Hello from MSBuild and Bazel";
        void Resync()
        {
            Contains(Fails("build", "//:graph"), stale);
            Bazel("run", "//:sync");
        }
        void App(int value)
        {
            string result = BazelStdout("run", "//:app");
            Contains(result, greeting);
            Check(result.Split('\n', StringSplitOptions.TrimEntries).Contains(value.ToString()), result);
        }

        for (int i = 0; i < 40; ++i)
            Write($"{folder}Source{i:00}.cs", $"public class Source{i:00} {{ public static int Value() => 0; }}\n");
        Write("App/Program.cs", $$"""
            using Hello;
            System.Console.WriteLine(Message.Text());
            System.Console.WriteLine(Source00.Value());
            return Message.Text() == "{{greeting}}" ? 0 : 1;
            """);
        foreach (var dir in new[] { "bin", "obj" }) Write($"Library/{dir}/Ignore.cs", "not C#");
        QuickstartSync();
        Bazel("run", "//:sync");
        QuickstartTargets();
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
        Bazel("test", "//:tests", "--test_output=errors");
        Bazel("run", "//:sync", "--", "--check");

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
    }
}
