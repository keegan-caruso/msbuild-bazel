internal sealed partial class Qualification
{
    private static void CheckActions(params string[] logs) =>
        ExecutionLogs.ExpectArtifactTools(string.Join(", ", logs),
            logs.SelectMany(log => ExecutionLogs.ExecutionLog(log, [], ["mnemonic", "commandArgs"])),
            cold: true, remote: false);

    private void ArtifactTools(string directory)
    {
        string root = NewRoot(directory);
        string workspace = WorkspaceFixtures.QuickstartWorkspace(Rules, Combine(root, "app"));
        string outputBase = Combine(root, "base"), log = Combine(root, "actions.json");
        string build = Combine(workspace, "BUILD.bazel");
        WorkspaceFixtures.AddLayout(workspace);
        File.AppendAllText(build, """

            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_sync")
            msbuild_sync(name="sync", projects=["App/App.csproj", "Tests/Tests.csproj"])

            """);
        Dictionary<string, string> environment = [];
        bool windows = OperatingSystem.IsWindows();
        if (windows)
        {
            string system = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            environment["PATH"] = Combine(system, "System32") + PathSeparator + system;
            environment["BAZEL_SH"] = Combine(root, "missing-bash.exe");
            environment["DOTNET_ROOT"] = environment["RULES_MSBUILD_DOTNET_ROOT"] = null!;
            File.AppendAllText(build, "msbuild_sync(name=\"cached\", projects=[\"App/App.csproj\", \"Tests/Tests.csproj\"], srcs=SOURCES)\n");
        }
        using var bazel = new BazelSession(this, workspace, ["--ignore_all_rc_files", "--output_base=" + outputBase], root, 900, environment);
        bazel.Invoke("build", "build", "//:app", "//:tests", "//:layout", "//:sync", "--execution_log_json_file=" + log, "--jobs=2");
        Require(Digest(Combine(workspace, "bazel-bin/layout.layout/sdk.json")) == Digest(Combine(workspace, "global.json")), "Layout mismatch");
        bazel.Invoke("sync", "run", "//:sync");
        bazel.Invoke("check", "run", "//:sync", "--", "--check");
        bazel.Invoke("test", "test", "//:tests", "--test_output=errors");
        bazel.Invoke("run", "run", "//:app");
        if (windows)
        {
            CheckActions(log);
            bazel.Invoke("quotes", "run", "//:app", "--", "both \" and ' quotes");
            bazel.Invoke("cached", "run", "//:cached");
            bazel.Invoke("cached-check", "run", "//:cached", "--", "--check");
        }
        else
        {
            EditFile(Combine(workspace, "App/App.csproj"), "</PropertyGroup>", "<UseAppHost>false</UseAppHost></PropertyGroup>", all: true);
            bazel.Invoke("refresh", "run", "//:sync");
            File.AppendAllText(build, """

                load(":graph.generated.bzl", "app_graph")
                app_graph(name="split", split_outputs=True)
                msbuild_graph_binary(name="split_app", graph=":split", project="App/App.csproj", native_runfiles=True)
                """);
            var splitLog = Combine(root, "split.json");
            bazel.Invoke("split", "run", "//:split_app", "--execution_log_json_file=" + splitLog);
            CheckActions(log, splitLog);
        }
    }
}
