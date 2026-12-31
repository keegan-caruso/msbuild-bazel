internal sealed partial class Scenario
{
    private void GroupRestore()
    {
        const string package = "Scoped.Fixture";
        string feed = Path.Combine(Scratch, "feed");
        Directory.CreateDirectory(feed);
        foreach (var (version, value) in new[] { ("1.0.0", 1), ("2.0.0", 2) })
        {
            var root = Path.Combine(Scratch, "pack-" + version);
            var project = Path.Combine(root, package + ".csproj");
            Write(project, $"""
                <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
                  <TargetFramework>net11.0</TargetFramework><Version>{version}</Version>
                </PropertyGroup></Project>
                """);
            Write(Path.Combine(root, "Number.cs"), $"public static class Number {{ public static int Value() => {value}; }}");
            Run(HostDotnet, "pack", project, "-o", feed, "-p:UseSharedCompilation=false", "-p:RestoreSources=" + feed, "-p:NuGetAudit=false");
            Copy(Path.Combine(feed, $"{package}.{version}.nupkg"), $"packages/{package}.{version}.nupkg");
        }

        string PackageProject(string version, bool executable = false, bool expose = false) => $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>{(executable ? "Exe" : "Library")}</OutputType></PropertyGroup>
              <ItemGroup><PackageReference Include="{package}" Version="{version}" GeneratePathProperty="{expose.ToString().ToLowerInvariant()}" /></ItemGroup>
            </Project>
            """;
        Write("Library/Library.csproj", PackageProject("1.0.0"));
        Write("Library/Message.cs", "public static class Message { public static int Get() => Number.Value(); }");
        Write("App/Program.cs", "System.Console.WriteLine(Message.Get());");
        Write("Tests/Tests.csproj", PackageProject("1.0.0", executable: true));
        Write("Tests/Program.cs", "System.Console.WriteLine(Number.Value());");
        Write(DirectoryProps, "<Project><PropertyGroup><Nullable>enable</Nullable></PropertyGroup></Project>");

        void Declare(string version)
        {
            string Lock(string suffix, string pin)
            {
                string archive = $"packages/{package}.{pin}.nupkg";
                string content = Convert.ToBase64String(SHA512.HashData(File.ReadAllBytes(archive)));
                return $"""
                    msbuild_nuget_package(name="package_{suffix}", package_id="{package}", version="{pin}",
                        archive="{archive}", archive_sha256="{Hash(archive)}", content_hash="{content}")
                    msbuild_package_lock(name="lock_{suffix}", packages=[":package_{suffix}"])
                    """;
            }
            Write(BuildFile, $$"""
                load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph", "msbuild_graph_binary", "msbuild_nuget_package", "msbuild_package_lock", "msbuild_project_group")
                load("@rules_msbuild//msbuild/testing:defs.bzl", "msbuild_contract")
                exports_files(["global.json"])
                {{Lock("app", version)}}
                {{Lock("tests", "1.0.0")}}
                COMMON = ["global.json", "Directory.Build.props"]
                msbuild_project_group(name="library", projects=["Library/Library.csproj"], framework="net11.0",
                    srcs=glob(["Library/*"]), shared_srcs=COMMON)
                msbuild_project_group(name="application", projects=["App/App.csproj"], framework="net11.0",
                    srcs=glob(["App/*"]), shared_srcs=COMMON, deps=[":library"], executable_projects=["App/App.csproj"])
                msbuild_project_group(name="independent", projects=["Tests/Tests.csproj"], framework="net11.0",
                    srcs=glob(["Tests/*"]), shared_srcs=COMMON, executable_projects=["Tests/Tests.csproj"])
                [msbuild_contract(name=name + "_sync", group=":" + group, qualification="restore", package_lock=":lock_" + name) for name, group in [("app", "application"), ("tests", "independent")]]
                [msbuild_graph(name=name + "_graph", contract=":" + name + "_sync")
                    for name in ["app", "tests"]]
                msbuild_graph_binary(name="app", graph=":app_graph", assembly="App/bin/Release/net11.0/App.dll")
                """);
        }

        string CleanRestore(string variant, string entry, params string[] projects)
        {
            string workspace = Path.Combine(Scratch, "restore-" + variant);
            foreach (var path in projects.Append(DirectoryProps).Append("global.json"))
                Copy(path, Path.Combine(workspace, path));
            In(workspace, () => Run(HostDotnet, "restore", entry, "--use-lock-file", "--source", feed,
                "--packages", Path.Combine(workspace, ".nuget"), "-p:Configuration=Release", "-p:NuGetAudit=false"));
            foreach (var project in projects)
            {
                string path = Path.Combine(Path.GetDirectoryName(project)!, "packages.lock.json");
                Copy(Path.Combine(workspace, path), path);
            }
            return workspace;
        }

        const string app = "App/App.csproj";
        string trace = Path.Combine(Scratch, "group-restore-actions.json");
        bool Cached(string name) => Json($"bazel-bin/{name}_graph.graph/report.json")["cachedPackageRestore"]!.GetValue<bool>();
        void Build(string[] restores)
        {
            Bazel("build", "//:app_graph", "//:tests_graph", "--jobs=1", "--disk_cache=", "--remote_cache=",
                "--execution_log_json_file=" + trace);
            var actual = Actions(trace).Where(action => (string?)action["mnemonic"] == "MSBuildGraphRestore")
                .Select(action => action["targetLabel"]!.ToString().Split(':').Last()).Order(StringComparer.Ordinal);
            Check(actual.SequenceEqual(restores), "Unexpected group Restore actions: " + string.Join(", ", actual));
        }
        void Assets(string clean, string graph, string project)
        {
            string path = project + "/obj/project.assets.json";
            var control = Json(Path.Combine(clean, path));
            var portable = Json($"bazel-bin/{graph}_graph_restore.restore/{path}");
            foreach (var field in new[] { "targets", "libraries", "projectFileDependencyGroups" })
                Check(JsonNode.DeepEquals(control[field], portable[field]), $"Different Restore assets for {project}: {field}");
        }

        string cleanApp = CleanRestore("initial-app", app, app, LibraryProject);
        string cleanTests = CleanRestore("initial-tests", "Tests/Tests.csproj", "Tests/Tests.csproj");
        Declare("1.0.0");
        Build(["app_graph_restore", "tests_graph_restore"]);
        Check(Cached("app") && Cached("tests"), "Build did not consume its portable Restore assets");
        Assets(cleanApp, "app", "App");
        Assets(cleanApp, "app", "Library");
        Assets(cleanTests, "tests", "Tests");
        Build([]);
        Append(BuildFile, "\nmsbuild_graph(name=\"force_split\", contract=\":tests_sync\", split_outputs=True)\n");
        Contains(Fails("build", "//:force_split", "--jobs=1"), "Project requires a standard reference boundary");

        // The ordinary contract supplies both source bytes and the package inventory.
        // Repeating identical declarations remains valid, independent of source order.
        Append(BuildFile, """

            TEST_FILES = glob(["Tests/*"])
            msbuild_contract(name="locked", projects=["Tests/Tests.csproj"], srcs=TEST_FILES+COMMON,
                qualification="restore", package_lock=":lock_tests")
            msbuild_graph(name="inherited_graph", contract=":locked")
            msbuild_graph(name="explicit_graph", contract=":locked", srcs=COMMON+TEST_FILES,
                package_lock=":lock_tests", cache_restore=False, managed_sdk=False)
            msbuild_contract(name="with_inputs", projects=["Tests/Tests.csproj"], srcs=TEST_FILES+COMMON,
                qualification="restore", package_lock=":lock_tests", package_inputs=["global.json"])
            msbuild_graph(name="custom_graph", contract=":with_inputs")
            msbuild_graph(name="forced_custom", contract=":with_inputs", cache_restore=True)
            msbuild_graph(name="wrong_sources", contract=":locked", srcs=TEST_FILES)
            msbuild_graph(name="extra_sources", contract=":locked", srcs=TEST_FILES+COMMON+["App/Program.cs"])
            msbuild_graph(name="other_lock", contract=":locked", package_lock=":lock_app")
            msbuild_graph(name="wrong_root", contract=":locked", source_root="Tests")

            """);
        Bazel("build", "//:inherited_graph", "//:explicit_graph", "//:custom_graph", "--jobs=1");
        Check(Cached("inherited") && !Cached("explicit") && !Cached("custom"), "Expected cached and fresh ordinary Restore");
        Contains(Fails("build", "//:forced_custom", "--jobs=1"), "cache_restore requires a contract with only authored sources");
        Check(JsonNode.DeepEquals(InventoryFiles("bazel-bin/inherited_graph.graph/workspace"),
            InventoryFiles("bazel-bin/explicit_graph.graph/workspace")), "Inherited locked graph output parity");
        foreach (string invalid in new[] { "wrong_sources", "extra_sources" })
            Contains(Fails("build", "//:" + invalid, "--jobs=1"), "graph srcs must match the selected closure");
        Contains(Fails("build", "//:other_lock", "--jobs=1"), "require the package lock selected by Sync");
        Contains(Fails("build", "//:wrong_root", "--jobs=1"), "workspace-relative sources from Sync");

        Append(LibraryLock, "\n");
        Build(["app_graph_restore"]);
        Assets(cleanApp, "app", "Library");

        Write(LibraryProject, PackageProject("2.0.0"));
        cleanApp = CleanRestore("updated-app", app, app, LibraryProject);
        Declare("2.0.0");
        Build(["app_graph_restore"]);
        Assets(cleanApp, "app", "Library");
        Check(BazelStdout("run", "//:app", "--jobs=1").Trim() == "2", "Updated package did not reach Build");

        Write(DirectoryProps, "<Project><PropertyGroup><Nullable>disable</Nullable></PropertyGroup></Project>");
        cleanApp = CleanRestore("shared-import-app", app, app, LibraryProject);
        cleanTests = CleanRestore("shared-import-tests", "Tests/Tests.csproj", "Tests/Tests.csproj");
        Build(["app_graph_restore", "tests_graph_restore"]);
        Assets(cleanApp, "app", "Library");
        Assets(cleanTests, "tests", "Tests");

        Write(LibraryProject, PackageProject("2.0.0", expose: true));
        Build(["app_graph_restore"]);
        Check(!Cached("app") && Cached("tests"), "Package path exposure must use in-action Restore");
        Check(BazelStdout("run", "//:app", "--jobs=1").Trim() == "2", "Fallback Build did not consume the package");

        Append(BuildFile, "\nmsbuild_graph(name=\"forced\", contract=\":app_sync\", cache_restore=True)\n");
        Contains(Fails("build", "//:forced", "--jobs=1"), "cache_restore is not supported");
        Append(BuildFile, "\nmsbuild_graph(name=\"wrong_lock\", contract=\":app_sync\", package_lock=\":lock_tests\", cache_restore=True)\n");
        Contains(Fails("build", "//:wrong_lock", "--jobs=1"), "require the package lock selected by Sync");
    }
}
