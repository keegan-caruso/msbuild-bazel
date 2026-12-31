internal sealed partial class Scenario
{
    public void Quickstart()
    {
        WindowsSdk();
        const string program = "App/Program.cs";
        void App(string? expected = null, int sync = 1)
        {
            var trace = Trace(Path.Combine(Scratch, "step-execution.json"), ["run", "//:app", .. CacheFlags()]);
            if (expected != null) Contains(trace.Output, expected);
            trace.Expect(("MSBuildSyncPrepare", sync), ("MSBuildGraph", 1));
        }
        void Tests() => Bazel("test", "//:tests", "--test_output=errors");
        void Workspace(bool graph = false, bool library = false)
        {
            const string app = "name = \"app\", project = \"App/App.csproj\", tests = [\"Tests/Tests.csproj\"], mappings = \"sources.json\"";
            const string lib = """name = "lib", project = "Library/Library.csproj", library = True, tests = ["Tests/Tests.csproj", "App/App.csproj"]""";
            Write(BuildFile, "load(\"@rules_msbuild//msbuild:defs.bzl\", \"msbuild_workspace\")\n" +
                (graph ? "load(\":graph.generated.bzl\", \"app_graph\")\n" : "") +
                "exports_files([\"global.json\"])\nmsbuild_workspace(" + (library ? lib : app) + (graph ? ", graph = app_graph" : "") + ")\n");
        }

        Bazel("query", "set(@dotnet//:sdk_win_x64 @dotnet//:runtime_win_x64)");
        App(Greeting);
        Tests();
        Write(program, "System.Console.WriteLine(\"updated app body\");\n");
        App("updated app body", sync: 0);
        Write("Library/Auto.cs", "public class Auto { public const string Value = \"auto source\"; }\n");
        Write(program, "System.Console.WriteLine(Auto.Value);\n");
        App("auto source");
        foreach (var path in new[] { Contract, GraphDefs }) Check(!File.Exists(path), $"Unexpected {path}");
        Delete("Library/Auto.cs");
        Write(program, "return 0;\n");
        App();
        const string project = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>

            """;
        Write(LibraryProject, project.Replace("</Project>",
            "  <Target Name=\"ReadSource\" BeforeTargets=\"Build\"><ReadLinesFromFile File=\"Message.cs\" /></Target>\n</Project>"));
        Contains(Fails("build", "//:contract"), "Compile membership requires plain C# SDK projects");
        Write(LibraryProject, project);
        Workspace();
        Write("sources.json", """{"projects":{"Library/Library.csproj":{"compileGlobs":["Library/*.cs"]}}}""" + "\n");
        WorkerSync();
        Workspace(graph: true);
        Bazel("run", "//:sync", "--", "--check");
        Write("Library/Added.cs", "public class Added { public const string Value = \"new source\"; }\n");
        Write(program, "System.Console.WriteLine(Added.Value);\n");
        Contains(Bazel("run", "//:app"), "new source");
        Tests();
        Bazel("build", "//:publish");
        Check(File.Exists("bazel-bin/publish.layout/App.dll"), "Missing published App.dll");
        Delete("Library/Added.cs");
        Bazel("run", "//:sync", "--", "--check");
        Write("App/Explicit.cs", "public class Explicit {}\n");
        string error = Fails("run", "//:sync", "--", "--check");
        Contains(error, "Added App/Explicit.cs");
        Contains(error, "bazel run //:sync");
        Write(program, "return 0;\n");
        Workspace(graph: true, library: true);
        WorkerSync();
        Bazel("build", "//:lib");
        Check(File.Exists("bazel-bin/lib.layout/Library.dll"), "Missing built Library.dll");
        Tests();
    }
}
