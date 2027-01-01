internal sealed partial class Scenario
{
    public void GroupPackages()
    {
        WindowsSdk();
        Write(BuildFile, """
            exports_files(["global.json"])
            """);
        Write("Library/BUILD.bazel", """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_project_group")
            msbuild_project_group(
                name = "group", projects = ["Library/Library.csproj"], framework = "net11.0",
                srcs = ["Library.csproj", "Message.cs", "BUILD.bazel"],
                shared_srcs = ["//:global.json"],
                visibility = ["//App:__pkg__"],
            )
            """);
        Write("App/BUILD.bazel", """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_contract", "msbuild_graph",
                 "msbuild_graph_binary", "msbuild_project_group", "msbuild_sync")
            msbuild_project_group(
                name = "group", projects = ["App/App.csproj"], framework = "net11.0",
                srcs = ["App.csproj", "Program.cs"], shared_srcs = ["//:global.json"],
                executable_projects = ["App/App.csproj"], deps = ["//Library:group"],
            )
            msbuild_contract(name = "contract", group = ":group")
            msbuild_graph(split_outputs = True, name = "lib", contract = ":contract", group = "//Library:group")
            msbuild_graph(split_outputs = True, name = "build", contract = ":contract", external_projects = [":lib"])
            msbuild_graph_binary(name = "app", graph = ":build", project = "App/App.csproj")
            msbuild_sync(name = "publish", projects = ["App/App.csproj"])
            """);
        Contains(BazelStdout("run", "//App:app", "--jobs=1"), Greeting);
        Contains(Fails("build", "//App:publish", "--nobuild"), "workspace root BUILD file");

        Write("Library/BUILD.bazel", """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_library", "msbuild_contract")
            msbuild_contract(name = "contract", group = ":library_group")
            msbuild_library(
                name = "library", project = "Library.csproj", framework = "net11.0",
                srcs = ["Message.cs"], shared_srcs = ["//:global.json"],
                visibility = ["//visibility:private"],
            )
            """);
        Write("App/BUILD.bazel", """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_binary", "msbuild_contract")
            msbuild_contract(name = "contract", group = ":app_group")
            msbuild_binary(
                name = "app", contract = ":contract", project = "App.csproj", framework = "net11.0", testonly = True,
                srcs = ["Program.cs"], shared_srcs = ["//:global.json"],
                deps = ["//Library:library"], visibility = ["//Tests:__pkg__"],
            )
            """);
        Write("Tests/BUILD.bazel", """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_test", "msbuild_contract")
            msbuild_contract(name = "contract", group = ":tests_group")
            msbuild_test(
                name = "tests", contract = ":contract", project = "Tests.csproj", framework = "net11.0",
                srcs = ["Program.cs"], shared_srcs = ["//:global.json"],
                deps = ["//App:app"],
            )
            """);
        Replace("Tests/Tests.csproj", "../Library/Library.csproj", "../App/App.csproj");
        Append("App/Program.cs", "\npublic static class Api { public static string Read() => Message.Text(); }\n");
        Write("Tests/Program.cs", "return Api.Read() == args[0] ? 0 : 1;");

        Contains(Fails("build", "//Library:library", "--nobuild"), "Specify contract on library in a subpackage");
        Replace("Library/BUILD.bazel", "project =", "contract = \":contract\", project =");
        Contains(Fails("build", "//Tests:tests", "--nobuild"), "not visible");
        Replace("Library/BUILD.bazel", "//visibility:private", "//App:__pkg__");
        Bazel("test", "//Tests:tests", "--jobs=1", "--test_output=errors", "--test_arg=" + Greeting);
        Replace("Library/Message.cs", Greeting, "Edited");
        var trace = Trace(Path.Combine(Temp, "packages-edit.json"), "test", "//Tests:tests",
            "--jobs=1", "--test_output=errors", "--test_arg=Edited");
        var compiled = trace.ExecutedTargets("MSBuildGraph").ToArray();
        Check(compiled.SequenceEqual(["library_graph"]),
            $"Library implementation edit compiled [{string.Join(", ", compiled)}]");
    }
}
