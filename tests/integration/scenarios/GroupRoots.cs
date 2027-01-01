internal sealed partial class Scenario
{
    public void GroupRoots()
    {
        WindowsSdk();
        var build = new BuildFileBuilder();
        build.Load("contract", "project_group", "graph", "graph_layout", "graph_binary", "library", "binary", "test");
        build.Group("lib", "Library");
        build.Group("app", "App", """deps = [":lib"], executable_projects = ["App/App.csproj"]""");
        build.Group("tests", "Tests", """deps = [":lib"], executable_projects = ["Tests/Tests.csproj"]""");
        build.Add("""
            msbuild_contract(name = "scoped", groups = [":app", ":tests"])
            msbuild_graph(name = "lib_build", contract = ":scoped", group = ":lib")
            msbuild_graph(name = "app_build", contract = ":scoped", group = ":app", external_projects = [":lib_build"])
            msbuild_graph(name = "tests_build", contract = ":scoped", group = ":tests", external_projects = [":lib_build"])
            msbuild_graph(name = "ambiguous", contract = ":scoped")
            msbuild_graph_layout(name = "delivery", graph = ":tests_build", project = "Tests/Tests.csproj")
            msbuild_graph_binary(name = "program", graph = ":app_build", project = "App/App.csproj")

            msbuild_contract(name = "contract", groups = [":service_group", ":unit_group"])
            msbuild_library(name = "shared", project = "Library/Library.csproj", framework = "net11.0",
                srcs = glob(["Library/*"]))
            msbuild_binary(name = "service", project = "App/App.csproj", framework = "net11.0", cache_restore = False,
                srcs = ["App/Program.cs"], deps = ["//:shared"])
            msbuild_test(name = "unit", project = "Tests/Tests.csproj", framework = "net11.0",
                srcs = ["Tests/Program.cs"], deps = [":shared"])
            msbuild_graph_layout(name = "unit_layout", graph = ":unit_graph", project = "Tests/Tests.csproj")
            """);
        Write(BuildFile, build.ToString());
        Contains(Fails("build", "//:ambiguous", "--nobuild"), "Select a group when using a multi-root contract");
        CheckGroupActions("//:scoped", null, "app", "tests");
        CheckGroupActions("//:scoped", "+group_contracts", "lib");
        foreach (var (root, project) in new[] { ("app", AppProject), ("tests", "Tests/Tests.csproj") })
        {
            var projects = Json(GroupContract("scoped", root))["Projects"]!.AsObject();
            Check(projects.Count == 2 && projects.ContainsKey(project) && projects.ContainsKey(LibraryProject),
                "Unexpected projects in " + root);
        }
        const string test = "bazel-bin/delivery.layout/Tests.dll";
        var trace = Trace(Path.Combine(Temp, "multi-root.json"), "build", "//:delivery", "//:app_build", "--jobs=1");
        GroupCompilers("shared group", trace, ["lib_build", "app_build", "tests_build"]);
        Run(HostDotnet, test);
        trace = Trace(Path.Combine(Temp, "project-macros.json"), "build", "//:shared", "//:service", "//:unit_layout", "--jobs=1");
        GroupCompilers("shared project", trace, ["shared_graph", "service_graph", "unit_graph"]);
        VerifyGroupLayout("project macros", "unit_layout", "delivery");
        Check((bool?)Json("bazel-bin/service_graph.graph/report.json")["partitionRestore"] == false,
            "Project macro ignored the inline Restore override");
        Contains(BazelStdout("run", "//:service", "--jobs=1"), Greeting);
        Bazel("test", "//:unit", "--jobs=1", "--test_output=errors");

        if (Rid is "osx-arm64" or "linux-arm64" or "linux-x64")
        {
            Append(BuildFile, """

                msbuild_graph(name = "direct_lib", contract = ":scoped", group = ":lib", cache_restore = True)
                msbuild_graph(name = "uncached_lib", contract = ":scoped", group = ":lib", cache_restore = False)
                msbuild_graph(name = "direct_tests", contract = ":scoped", group = ":tests", cache_restore = True,
                    external_projects = [":direct_lib"])
                msbuild_graph_layout(name = "direct_delivery", graph = ":direct_tests", project = "Tests/Tests.csproj")
                """);
            Bazel("build", "//:direct_delivery", "//:delivery", "//:uncached_lib", "--jobs=1", "--@rules_msbuild//msbuild:sandbox_inputs");
            VerifyGroupLayout("direct cached groups", "direct_delivery", "delivery");
            var uncached = Json("bazel-bin/uncached_lib.graph/report.json");
            Check((bool?)uncached["partitionRestore"] == false && uncached["sandboxInputCount"] == null,
                "Uncached group should use staged inputs and fresh Restore");
            foreach (var name in new[] { "direct_lib", "direct_tests", "lib_build", "tests_build" })
            {
                var report = Json($"bazel-bin/{name}.graph/report.json");
                Check((bool?)report["partitionRestore"] == true && ((int?)report["sandboxInputCount"] > 0) ==
                    name.StartsWith("direct_", StringComparison.Ordinal), name + " Restore and sandbox selection");
            }
        }

        // The application is now both a root and a reference dependency.
        Replace("Tests/Tests.csproj", "../Library/Library.csproj", "../App/App.csproj");
        Replace(BuildFile, """deps = [":lib"], executable_projects = ["Tests/Tests.csproj"]""",
            """deps = [":app"], executable_projects = ["Tests/Tests.csproj"]""");
        Replace(BuildFile, """group = ":tests", external_projects = [":lib_build"]""",
            """group = ":tests", external_projects = [":app_build"]""");
        Replace(BuildFile, """deps = [":shared"]""", """deps = [":service"]""");
        Replace(BuildFile, """name = "service",""", """name = "service", testonly = True,""");
        Append("App/Program.cs", "\npublic static class Api { public static string Read() => Message.Text(); }\n");
        Write("Tests/Program.cs", """return Api.Read() == "Hello from MSBuild and Bazel" ? 0 : 1;""");
        Bazel("build", "//:delivery", "--jobs=1");
        Run(HostDotnet, test);
        Check((int?)Json("bazel-bin/tests_build.graph/report.json")["compilerTasks"] == 1,
            "Tests recompiled the executable dependency");
        Bazel("test", "//:unit", "--jobs=1", "--test_output=errors");

        Replace(AppProject, ">Exe<", ">WinExe<");
        Replace(BuildFile, """executable_projects = ["App/App.csproj"]""", """winexe_projects = ["App/App.csproj"]""");
        Replace(BuildFile, """name = "service",""", """name = "service", output_type = "WinExe",""");
        Bazel("build", "//:delivery", "//:program", "--jobs=1");
        Run(HostDotnet, test);
        Bazel("test", "//:unit", "--jobs=1", "--test_output=errors");
        Replace(AppProject, "</PropertyGroup>", "<ProduceReferenceAssembly>false</ProduceReferenceAssembly></PropertyGroup>");
        if (!OperatingSystem.IsWindows())
            Contains(Fails("build", "//:app_build", "--jobs=1"), "Set cache_restore = False");
        Replace(BuildFile, """name = "app_build",""", """name = "app_build", cache_restore = False,""");
        Contains(Fails("build", "//:app_build", "--jobs=1"), "App/obj/Release/net11.0/ref/App.dll");
    }
}
