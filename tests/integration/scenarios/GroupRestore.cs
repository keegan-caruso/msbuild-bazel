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
                load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph", "msbuild_graph_binary", "msbuild_group_contract", "msbuild_nuget_package", "msbuild_package_lock", "msbuild_project_group")
                load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")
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
                [msbuild_sync(name=name + "_sync", group=":" + group, contract_only=True,
                    resolve_references=False, package_lock=":lock_" + name) for name, group in [("app", "application"), ("tests", "independent")]]
                [msbuild_group_contract(name=name + "_contract", sync=":" + name + "_sync", group=":" + group)
                    for name, group in [("app", "application"), ("tests", "independent")]]
                [msbuild_graph(name=name + "_graph", contract=":" + name + "_contract", cache_restore=True, linux_stable_paths=False)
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

        Append(BuildFile, "\nmsbuild_graph(name=\"wrong_lock\", contract=\":app_contract\", package_lock=\":lock_tests\", cache_restore=True)\n");
        Contains(Fails("build", "//:wrong_lock", "--jobs=1"), "require the package lock selected by Sync");
    }
}
