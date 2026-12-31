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
    }
}
