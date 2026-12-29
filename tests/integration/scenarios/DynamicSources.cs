internal sealed partial class Scenario
{
    private void DynamicSources()
    {
        DynamicSources(recursive: false);
        RestoreFixture();
        DynamicSources(recursive: true);
    }

    private void DynamicSources(bool recursive)
    {
        string variant = recursive ? "recursive" : "flat";
        const string sources = "Library/Sources/", value = sources + "Value.cs", program = "App/Program.cs";
        const string restore = "bazel-bin/graph_restore.restore/prepared/manifest.json";
        const string graph = """app_graph(name = "graph")""";
        const string stable = """app_graph(name = "graph", linux_stable_paths = True, profile_build = True)""";
        string added = sources + (recursive ? "New/Deep/Added.cs" : "Added.cs");
        string renamed = sources + (recursive ? "Moved/Deep/Renamed.cs" : "Renamed.cs");
        Write(DirectoryProps, $"<Project><PropertyGroup><QualificationNonce>{Guid.NewGuid():N}</QualificationNonce></PropertyGroup></Project>\n");
        WorkerNode(LibraryProject, """<ItemGroup><Compile Remove="Sources/**/Excluded*.cs" /></ItemGroup>""");
        Write(value, """
            public static partial class SourceValue {
                public static int Value() { int value = 1; Added(ref value); return value; }
                static partial void Added(ref int value);
            }
            """);
        Write(program, "System.Console.WriteLine(SourceValue.Value());\n");
        if (recursive)
        {
            WorkerNode(LibraryProject, """<ItemGroup><Compile Remove="Sources/**/bin/**/*.cs;Sources/**/obj/**/*.cs" /></ItemGroup>""");
            foreach (string dir in new[] { "bin", "obj", ".hidden" })
                Write($"{sources}Ignored/{dir}/Deep/IgnoredTree.cs", "#error IgnoredTreeFailure\n");
        }
        var projects = new Dictionary<string, object> { [LibraryProject] = new { compileGlobs = new[] { sources + (recursive ? "**/*.cs" : "*.cs") } } };
        WorkerWrite("mappings.json", new { projectDefaults = new { preparedRestore = true }, projects });
        QuickstartSync();
        Replace(BuildFile, "name = \"sync\",", "name = \"sync\", mappings = \"mappings.json\",");
        WorkerSync();
        QuickstartTargets();
        Replace(BuildFile, graph, stable);
        var generated = WorkerOutputs();
        string cache = Env("DYNAMIC_SOURCE_CACHE_URL");
        string[] options = cache == "" ? WorkerFlags : [..WorkerFlags, "--remote_cache=" + cache, "--remote_cache_async=false", "--remote_download_outputs=all"];
        string? restored = null;

        void Exercise(string row, int expected)
        {
            var log = $"{Temp}/{variant}-{row}.execution.json";
            WorkerRun(expected, flags: [..options, "--execution_log_json_file=" + log]);
            var report = Json("bazel-bin/graph.graph/report.json");
            Check((int)report["evaluatedProjects"]! >= 3 && !report.AsObject().ContainsKey("hits"), row);
            Check(generated == WorkerOutputs(), $"Generated graph changed during {row}");
            Copy("bazel-bin/graph.graph/report.json", $"{Temp}/{variant}-{row}.json");
            if (row == "remote-recovery") RemoteHits(log, ("MSBuildGraphRestore", 1));
            else if (restored == null)
            {
                restored = Hash(restore);
                Check(!recursive || !Read(log).Contains("IgnoredTree.cs"), "Ignored tree in execution log");
            }
            else Check(Hash(restore) == restored && !Actions(log).Any(a => (string?)a["mnemonic"] == "MSBuildGraphRestore"),
                $"Unexpected Restore during {row}");
        }
        static string[] Products() => (from project in new[] { "App", "Library", "Tests" }
                                       from item in FileHashes($"{GraphWorkspace}/{project}/bin")
                                       select project + "/" + item.Item1 + " " + item.Item2).ToArray();
        void Reject(string error) => Contains(Fails(["build", "//:graph", ..options]), error);
        void VerifySync() => Bazel(["run", "//:sync", ..options, "--", "--check"]);

        Exercise("seed", 1);
        Write(added, "public static partial class SourceValue { static partial void Added(ref int value) { value = 2; } }\n");
        Exercise("added", 2);
        Replace(added, "value = 2", "value = 3");
        Exercise("body", 3);
        Directory.CreateDirectory(Path.GetDirectoryName(renamed)!);
        File.Move(added, renamed);
        Exercise("renamed", 3);
        Delete(renamed);
        Append(value, "\n// removed member\n");
        Exercise("removed", 1);
        Write(program, "System.Console.WriteLine(4);\n");
        Delete(value);
        Exercise("empty", 4);
        VerifySync();
        var cached = Products();
        WorkerRun(4);
        Check(cached.SequenceEqual(Products()), "Product parity without caches");

        Write(sources + "Excluded.cs", "public class Excluded {}\n");
        Reject("Compile items");
        Delete(sources + "Excluded.cs");
        Write(sources + "Failure.cs", "#error DynamicSourceFailure\n");
        Reject("DynamicSourceFailure");
        Delete(sources + "Failure.cs");
        Append("Library/Message.cs", "\n// after failed member\n");
        Exercise("recovery", 4);
        if (cache != "")
        {
            var recovery = Products();
            Shutdown();
            var previous = OutputBase;
            OutputBase = Scratch + "/fresh-cache-client-" + variant;
            options = [..options, "--remote_upload_local_results=false"];
            try
            {
                Exercise("remote-recovery", 4);
                Check(recovery.SequenceEqual(Products()), "Recovered product parity");
            }
            finally
            {
                Shutdown();
                OutputBase = previous;
            }
        }

        string boundary = sources + (recursive ? "New/Empty/Package/" : "") + BuildFile;
        Write(boundary, "exports_files([])\n");
        Reject("Compile glob crosses a Bazel package");
        Delete(boundary);
        Write(sources + "Generated.cs", "public class Generated {}\n");
        var original = Read(BuildFile);
        Append(BuildFile, """genrule(name = "generated_source", outs = ["Library/Sources/Generated.cs"], cmd = "echo 'public class Generated {}' > $@")""" + "\n");
        Reject("Compile globs require authored source files");
        Write(BuildFile, original);
        Delete(sources + "Generated.cs");
        Append(LibraryProject, "\n<!-- changed definition -->\n");
        Reject("Graph definition changed; rerun sync");

        var folder = "$(MSBuildProjectDirectory)/Sources" + (recursive ? "/TaskCreated/New" : "");
        Write(DirectoryTargets, $$"""
            <Project><Target Name="MutateMembership" BeforeTargets="CoreCompile" Condition="'$(MSBuildProjectName)' == 'Library'">
              <MakeDir Directories="{{folder}}" />
              <WriteLinesToFile File="{{folder}}/TaskCreated.cs" Lines="public class TaskCreated {}" Overwrite="true" />
            </Target></Project>
            """);
        var documents = new Dictionary<string, object> {
            [DirectoryTargets] = new { sha256 = Hash(DirectoryTargets), targets = new[] { "MutateMembership" }, tasks = Array.Empty<string>(), inputs = Array.Empty<string>() }
        };
        WorkerWrite("mappings.json", new { projectDefaults = new { preparedRestore = true, documents }, projects });
        Bazel(["run", "//:sync", ..options]);
        Reject("Build modified Compile glob membership");

        // Default fresh-action builds also consume globs without preparation.
        Delete(DirectoryTargets);
        WorkerWrite("mappings.json", new { projects });
        Write(sources + "NewValue.cs", "public class NewValue { public static int Value() => 5; }\n");
        Write(program, "System.Console.WriteLine(NewValue.Value());\n");
        Bazel(["run", "//:sync", ..options]);
        Replace(BuildFile, stable, graph);
        generated = WorkerOutputs();
        WorkerRun(5);
        Delete(sources + "NewValue.cs");
        Write(program, "System.Console.WriteLine(6);\n");
        WorkerRun(6);
        Check(generated == WorkerOutputs(), "Default graph changed");
        VerifySync();
        if (!recursive) return;

        // Root globs ignore Bazel's convenience symlinks and output trees.
        Delete("App", "Tests");
        Write("NuGet.Config", "<configuration><packageSources><clear /></packageSources></configuration>\n");
        Write("App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup>
            <ItemGroup><Compile Remove="**/bin/**/*.cs;**/obj/**/*.cs;bazel-*/**/*.cs" /></ItemGroup></Project>
            """);
        Write(sources + "bazel-Value.cs", "public class RootValue { public static int Value() => 7; }\n");
        Write("Program.cs", "System.Console.WriteLine(RootValue.Value());\n");
        Write("mappings.json", """{"projects":{"App.csproj":{"compileGlobs":["**/*.cs"]}}}""");
        Write(BuildFile, """
            load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")
            msbuild_sync(name = "sync", projects = ["App.csproj"], mappings = "mappings.json")

            """);
        Bazel(["run", "//:sync", ..options]);
        Append(BuildFile, """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_binary")
            load(":graph.generated.bzl", "app_graph")
            app_graph(name = "graph")
            msbuild_graph_binary(name = "app", graph = ":graph", project = "App.csproj")

            """);
        WorkerRun(7);
        VerifySync();
    }
}
