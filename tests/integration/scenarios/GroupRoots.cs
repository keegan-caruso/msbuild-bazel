internal sealed partial class Scenario
{
    public void GroupRoots()
    {
        WindowsSdk();
        var build = new BuildFileBuilder();
        build.Load("contract", "project_group", "graph", "graph_layout", "graph_binary");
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

        // The application is now both a root and a reference dependency.
        Replace("Tests/Tests.csproj", "../Library/Library.csproj", "../App/App.csproj");
        Replace(BuildFile, """deps = [":lib"], executable_projects = ["Tests/Tests.csproj"]""",
            """deps = [":app"], executable_projects = ["Tests/Tests.csproj"]""");
        Replace(BuildFile, """group = ":tests", external_projects = [":lib_build"]""",
            """group = ":tests", external_projects = [":app_build"]""");
        Append("App/Program.cs", "\npublic static class Api { public static string Read() => Message.Text(); }\n");
        Write("Tests/Program.cs", """return Api.Read() == "Hello from MSBuild and Bazel" ? 0 : 1;""");
        Bazel("build", "//:delivery", "--jobs=1");
        Run(HostDotnet, test);
        Check((int?)Json("bazel-bin/tests_build.graph/report.json")["compilerTasks"] == 1,
            "Tests recompiled the executable dependency");

        Replace(AppProject, ">Exe<", ">WinExe<");
        Replace(BuildFile, """executable_projects = ["App/App.csproj"]""", """winexe_projects = ["App/App.csproj"]""");
        Bazel("build", "//:delivery", "//:program", "--jobs=1");
        Run(HostDotnet, test);
        Replace(AppProject, "</PropertyGroup>", "<ProduceReferenceAssembly>false</ProduceReferenceAssembly></PropertyGroup>");
        Contains(Fails("build", "//:app_build", "--jobs=1"), "App/obj/Release/net11.0/ref/App.dll");
    }
}
