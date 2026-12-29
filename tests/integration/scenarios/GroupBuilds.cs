internal sealed partial class Scenario
{
    private const string GroupBuildDeclarations = """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph", "msbuild_graph_binary", "msbuild_graph_layout",
                 "msbuild_group_contract", "msbuild_project_group")
            load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")

            msbuild_project_group(name = "leaf", projects = ["Leaf/Leaf.csproj"], framework = "net11.0",
                srcs = glob(["Leaf/*"]))
            msbuild_project_group(name = "left", projects = ["Left/Left.csproj"], framework = "net11.0",
                srcs = glob(["Left/*"]), deps = [":leaf"])
            msbuild_project_group(name = "right", projects = ["Right/Right.csproj"], framework = "net11.0",
                srcs = glob(["Right/*"]), deps = [":leaf"])
            msbuild_project_group(name = "app", projects = ["App/App.csproj"], framework = "net11.0",
                srcs = glob(["App/*"]), deps = [":left", ":right"], executable_projects = ["App/App.csproj"])

            msbuild_sync(name = "scoped", group = ":app", contract_only = True,
                package_build = False, compile_membership = True)
            msbuild_group_contract(name = "leaf_contract", sync = ":scoped", group = ":leaf")
            msbuild_group_contract(name = "left_contract", sync = ":scoped", group = ":left")
            msbuild_group_contract(name = "right_contract", sync = ":scoped", group = ":right")
            msbuild_group_contract(name = "app_contract", sync = ":scoped", group = ":app")

            msbuild_graph(name = "leaf_build", contract = ":leaf_contract", split_outputs = True)
            msbuild_graph(name = "left_build", contract = ":left_contract", split_outputs = True,
                external_projects = [":leaf_build"])
            msbuild_graph(name = "right_build", contract = ":right_contract", split_outputs = True,
                external_projects = [":leaf_build"])
            msbuild_graph(name = "app_build", contract = ":app_contract", split_outputs = True,
                external_projects = [":left_build", ":right_build"])

            SOURCES = glob(["App/*", "Leaf/*", "Left/*", "Right/*"])
            msbuild_sync(name = "whole_contract", projects = ["App/App.csproj"], srcs = SOURCES,
                contract_only = True, package_build = False)
            msbuild_graph(name = "whole", contract = ":whole_contract", srcs = SOURCES,
                profile_build = True, project_outputs = {"App/App.csproj|net11.0": ["App/bin/Release/net11.0", "App.dll", "Exe"]})
            msbuild_graph_layout(name = "control", graph = ":whole", project = "App/App.csproj")
            msbuild_graph_layout(name = "delivery", graph = ":app_build", project = "App/App.csproj")
            msbuild_graph_binary(name = "program", graph = ":app_build", project = "App/App.csproj")

            msbuild_graph(name = "missing", contract = ":app_contract", split_outputs = True,
                external_projects = [":left_build"])
            msbuild_sync(name = "other_sync", group = ":left", contract_only = True, package_build = False)
            msbuild_group_contract(name = "other_contract", sync = ":other_sync", group = ":leaf")
            msbuild_graph(name = "other_leaf", contract = ":other_contract", split_outputs = True)
            msbuild_graph(name = "mismatch", contract = ":left_contract", split_outputs = True,
                external_projects = [":other_leaf"])

            """;

    private void GroupBuilds()
    {
        Diamond();
        Write(BuildFile, GroupBuildDeclarations);
        const string leafReference = "bazel-bin/leaf_build.graph/files/Leaf/obj/Release/net11.0/ref/Leaf.dll";
        const string leafRuntime = "bazel-bin/delivery.layout/Leaf.dll";
        VerifyGroupBuild("cold", 2, "leaf_build", "left_build", "right_build", "app_build");
        string referenceDigest = Hash(leafReference), runtimeDigest = Hash(leafRuntime);
        VerifyGroupBuild("no-op", 2);
        Replace("Leaf/Code.cs", "=> 1", "=> 2");
        VerifyGroupBuild("private body", 4, "leaf_build");
        Check(BazelStdout("run", "//:program", "--jobs=1").Trim() == "4", "Grouped binary did not pick up the new runtime DLL");
        Check(Hash(leafReference) == referenceDigest && Hash(leafRuntime) != runtimeDigest, "Private edit changed the reference boundary or left a stale runtime copy");
        Replace("Leaf/Code.cs", "{ public", "{ public const int NewValue = 42; public");
        VerifyGroupBuild("public API", 4, "leaf_build", "left_build", "right_build", "app_build");
        Check(Hash(leafReference) != referenceDigest, "Public API edit did not change the reference assembly");
        Contains(Fails("build", "//:missing", "--jobs=1"), "Missing direct external project group builds");
        Contains(Fails("build", "//:mismatch", "--jobs=1"), "External group builds must select contracts from the same Sync target");

        Replace(BuildFile, """name = "right", projects""", """name = "right", assembly_names = {"Right/Right.csproj": "left"}, projects""");
        Contains(Fails("build", "//:app_build", "--jobs=1"), "Split group contracts require distinct assembly names");
        Write(BuildFile, GroupBuildDeclarations);

        Replace(BuildFile, ", compile_membership = True", "");
        Replace("App/App.csproj", """<ProjectReference Include="../Right/Right.csproj" />""",
            """<ProjectReference Include="../Right/Right.csproj" Condition="'$(Configuration)' == 'Debug'" />""");
        Replace("App/Code.cs", "Left.Value() + Right.Value()", "Left.Value()");
        Bazel("build", "//:delivery", "//:control", "--jobs=1");
        Check(!File.Exists("bazel-bin/delivery.layout/Right.dll"), "Inactive group leaked its runtime implementation");
        Check(JsonNode.DeepEquals(InventoryFiles("bazel-bin/delivery.layout"), InventoryFiles("bazel-bin/control.layout")), "Inactive edge runtime layout parity");

        GroupBuildsWithDirectCompilerReferences();
    }

    private void GroupBuildsWithDirectCompilerReferences()
    {
        Diamond();
        Write("mappings.json", """
            {"projectDefaults":{"referenceBoundary":true,"properties":{"DisableTransitiveProjectReferences":"true"}}}
            """);
        string declarations = GroupBuildDeclarations
            .Replace("package_build = False, compile_membership = True", """package_build = False, mappings = "mappings.json" """)
            .Replace("contract_only = True, package_build = False)", """contract_only = True, package_build = False, mappings = "mappings.json")""");
        Write(BuildFile, declarations.Replace("split_outputs = True", "split_outputs = True, cache_restore = True, linux_stable_paths = False"));
        VerifyGroupBuild("direct references with cached Restore", 2, "leaf_build", "left_build", "right_build", "app_build");
        const string leafReference = "bazel-bin/leaf_build.graph/files/Leaf/obj/Release/net11.0/ref/Leaf.dll";
        const string leafRuntime = "bazel-bin/delivery.layout/Leaf.dll";
        string referenceDigest = Hash(leafReference), runtimeDigest = Hash(leafRuntime);
        Replace("Leaf/Code.cs", "=> 1", "=> 2");
        VerifyGroupBuild("direct references after a private edit", 4, "leaf_build");
        Check(Hash(leafReference) == referenceDigest && Hash(leafRuntime) != runtimeDigest,
            "A private edit should refresh the runtime without changing the reference");

        Write(BuildFile, declarations);
        Replace("Leaf/Code.cs", "=> 2", "=> 3");
        VerifyGroupBuild("direct references with in-action Restore", 6, "leaf_build", "left_build", "right_build", "app_build");
    }

    private void LockedGroupBuilds()
    {
        Diamond();
        const string package = "Scoped.Build.Fixture";
        const string leaf = "Leaf/Leaf.csproj";
        string feed = Path.Combine(Scratch, "feed");
        Directory.CreateDirectory(feed);
        void Declare(string version, int value)
        {
            string project = Path.Combine(Scratch, "package-" + version, package + ".csproj");
            Write(project, $"""
                <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
                  <TargetFramework>net11.0</TargetFramework><Version>{version}</Version>
                </PropertyGroup></Project>
                """);
            Write(Path.Combine(Path.GetDirectoryName(project)!, "Number.cs"), $"public static class Number {{ public static int Value() => {value}; }}");
            Run(HostDotnet, "pack", project, "-o", feed, "-p:UseSharedCompilation=false", "-p:RestoreSources=" + feed, "-p:NuGetAudit=false");
            string archive = $"packages/{package}.{version}.nupkg";
            Copy(Path.Combine(feed, Path.GetFileName(archive)), archive);

            string restore = Path.Combine(Scratch, "restore-" + version);
            string[] projects = ["App/App.csproj", leaf, "Left/Left.csproj", "Right/Right.csproj"];
            foreach (string path in projects.Append("global.json"))
                Copy(path, Path.Combine(restore, path));
            In(restore, () => Run(HostDotnet, "restore", projects[0], "--use-lock-file", "--source", feed,
                "--packages", Path.Combine(restore, ".nuget"), "-p:Configuration=Release", "-p:NuGetAudit=false"));
            foreach (string path in projects)
            {
                string lockFile = Path.Combine(Path.GetDirectoryName(path)!, "packages.lock.json");
                Copy(Path.Combine(restore, lockFile), lockFile);
            }

            var manifest = Convert.ToBase64String(SHA512.HashData(File.ReadAllBytes(archive)));
            string declarations = GroupBuildDeclarations
                .Replace("""load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")""", $$"""
                    load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")
                    load("@rules_msbuild//msbuild:defs.bzl", "msbuild_nuget_package", "msbuild_package_lock")
                    msbuild_nuget_package(name = "number", package_id = "{{package}}", version = "{{version}}",
                        archive = "{{archive}}", archive_sha256 = "{{Hash(archive)}}", content_hash = "{{manifest}}")
                    msbuild_package_lock(name = "lock", packages = [":number"])
                    """)
                .Replace("package_build = False, compile_membership = True", """package_lock = ":lock", mappings = "mappings.json" """)
                .Replace("contract_only = True, package_build = False)", """contract_only = True, package_lock = ":lock", mappings = "mappings.json")""")
                .Replace("split_outputs = True", "split_outputs = True, cache_restore = True, linux_stable_paths = False")
                .Replace("""name = "whole", contract = ":whole_contract", srcs = SOURCES,""",
                    """name = "whole", contract = ":whole_contract", srcs = SOURCES, package_lock = ":lock", linux_stable_paths = False,""");
            Write(BuildFile, declarations);
        }

        Replace(leaf, "</Project>", $"""
            <ItemGroup><PackageReference Include="{package}" Version="1.0.0" /></ItemGroup></Project>
            """);
        Write("Leaf/Code.cs", "public static class Leaf { public static int Value() => Number.Value(); }");
        Write("mappings.json", """{"projectDefaults":{"referenceBoundary":true,"properties":{"DisableTransitiveProjectReferences":"true"}}}""");
        Declare("1.0.0", 7);
        VerifyGroupBuild("locked cold", 14, "leaf_build", "left_build", "right_build", "app_build");
        Check(Json("bazel-bin/app_build.graph/report.json")["cachedPackageRestore"]!.GetValue<bool>(), "Grouped Build did not consume portable Restore");
        Replace("Leaf/Code.cs", "=> Number.Value()", "=> Number.Value() + 1");
        VerifyGroupBuild("locked private body", 16, "leaf_build");
        Replace(leaf, "Version=\"1.0.0\"", "Version=\"2.0.0\"");
        Declare("2.0.0", 9);
        VerifyGroupBuild("locked package update", 20, "leaf_build", "left_build", "right_build", "app_build");
        Check(Json("bazel-bin/app_build.graph/report.json")["cachedPackageRestore"]!.GetValue<bool>(), "Updated package did not use portable Restore");
    }

    private void VerifyGroupBuild(string edit, int expected, params string[] compiled)
    {
        string trace = Path.Combine(Temp, "group-builds.json");
        Bazel("build", "//:delivery", "//:control", "--jobs=1", "--execution_log_json_file=" + trace);
        GroupCompilers(edit, trace, compiled);
        if (compiled.Length > 0)
            VerifyWholeCompile(edit, trace, 4);
        VerifyGroupLayout(edit, "delivery", "control");
        Check(Run(HostDotnet, "bazel-bin/delivery.layout/App.dll").Trim() == expected.ToString(), edit + " result");
    }

    private static void GroupCompilers(string edit, string trace, string[] compiled)
    {
        var actual = Actions(trace)
            .Where(action => (string?)action["mnemonic"] == "MSBuildGraph" && (bool?)action["cacheHit"] != true)
            .Select(action => action["targetLabel"]!.ToString().Split(':').Last())
            .Where(name => name != "whole").Order(StringComparer.Ordinal).ToArray();
        Check(actual.SequenceEqual(compiled.Order(StringComparer.Ordinal)),
            $"{edit} compiled [{string.Join(", ", actual)}], expected [{string.Join(", ", compiled)}]");
        foreach (string graph in actual)
        {
            Check((int?)Json($"bazel-bin/{graph}.graph/report.json")["compilerTasks"] == 1, $"{edit} compiler count for {graph}");
        }
        Console.WriteLine($"{edit} compiled [{string.Join(", ", actual)}]");
    }

    private static void VerifyWholeCompile(string edit, string trace, int count)
    {
        var whole = Actions(trace).Where(action => (string?)action["mnemonic"] == "MSBuildGraph"
            && action["targetLabel"]!.ToString().EndsWith(":whole", StringComparison.Ordinal)).ToArray();
        Check(whole.Length == 1 && (bool?)whole[0]["cacheHit"] != true, edit + " did not run the whole-graph control");
        int? actual = (int?)Json("bazel-bin/whole.graph/report.json")["compilerTasks"];
        Check(actual == count, $"{edit} whole graph ran {actual} compilers, expected {count}");
    }

    private static void VerifyGroupLayout(string edit, string actual, string control)
    {
        var grouped = InventoryFiles($"bazel-bin/{actual}.layout");
        var clean = InventoryFiles($"bazel-bin/{control}.layout");
        var differences = grouped.Select(file => file.Key).Union(clean.Select(file => file.Key))
            .Where(path => !JsonNode.DeepEquals(grouped[path], clean[path]));
        Check(grouped.Count > 0 && !differences.Any(), $"{edit} runtime layout differences: {string.Join(", ", differences)}");
    }
}
