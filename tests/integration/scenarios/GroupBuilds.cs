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
        VerifyGroupPublication("leaf_build", "Leaf", true, false);
        VerifyGroupPublication("left_build", "Left", true);
        VerifyGroupPublication("right_build", "Right", true);
        VerifyGroupPublication("app_build", "App", true);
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

        // Selection can prune every external binding. Bazel still expects
        // the copy index declared for the group's possible dependencies.
        Replace("App/App.csproj", """<ProjectReference Include="../Left/Left.csproj" />""",
            """<ProjectReference Include="../Left/Left.csproj" Condition="'$(Configuration)' == 'Debug'" />""");
        Replace("App/Code.cs", "Left.Value()", "7");
        Bazel("build", "//:delivery", "//:control", "--jobs=1");
        Check(Json("bazel-bin/app_build.graph/copies/App/bin/Release/net11.0.json").AsArray().Count == 0, "Inactive group must publish an empty copy index");
        VerifyGroupLayout("all external references inactive", "delivery", "control");

        GroupBuildsWithDirectCompilerReferences();
        SelectedGroupBuilds();
        SelectedGroupPathExports();
    }

    private static string SelectGroupLayouts(string declarations) => declarations
        .Replace("name = \"leaf_build\", contract", "name = \"leaf_build\", output_layouts = [], contract")
        .Replace("name = \"left_build\", contract", "name = \"left_build\", output_layouts = [], contract")
        .Replace("name = \"right_build\", contract", "name = \"right_build\", output_layouts = [], contract")
        .Replace("name = \"app_build\", contract", "name = \"app_build\", output_layouts = [\"App/App.csproj\"], contract");

    private static void VerifyGroupPublication(string graph, string project, bool selected, bool copies = true)
    {
        string root = $"bazel-bin/{graph}.graph";
        string directory = $"{project}/bin/Release/net11.0";
        foreach (string path in new[] { $"{directory}/{project}.dll", $"{directory}/{project}.pdb", $"{project}/obj/Release/net11.0/ref/{project}.dll" })
            Check(File.Exists($"{root}/files/{path}"), $"{graph} lost individual output {path}");
        Check(Directory.Exists($"{root}/extras/{directory}") == selected, graph + " runtime directory selection");
        Check(File.Exists($"{root}/copies/{directory}.json") == (selected && copies), graph + " copy index selection");
        if (Directory.Exists(root + "/other"))
            Check(!Directory.EnumerateFiles(root + "/other", "*", SearchOption.AllDirectories).Any(),
                graph + " leaked private runtime products into other/");
    }

    private void SelectedGroupBuilds()
    {
        Reset();
        Diamond();
        Copy("App/App.csproj", "App2/App2.csproj");
        Write("App2/Code.cs", "System.Console.WriteLine(Left.Value() + Right.Value());");
        string declarations = SelectGroupLayouts(GroupBuildDeclarations)
            .Replace("\"msbuild_group_contract\", \"msbuild_project_group\")", "\"msbuild_group_contract\", \"msbuild_project_group\", \"msbuild_graph_output\")")
            .Replace("projects = [\"App/App.csproj\"], framework", "projects = [\"App/App.csproj\", \"App2/App2.csproj\"], framework")
            .Replace("glob([\"App/*\"])", "glob([\"App/*\", \"App2/*\"])")
            .Replace("executable_projects = [\"App/App.csproj\"]", "executable_projects = [\"App/App.csproj\", \"App2/App2.csproj\"]")
            .Replace("output_layouts = [\"App/App.csproj\"]", "output_layouts = [\"App/App.csproj\", \"App2/App2.csproj\"]")
            .Replace("name = \"left_build\", output_layouts = []", "name = \"left_build\", output_layouts = [\"Left/Left.csproj\"]")
            .Replace("SOURCES = glob([\"App/*\",", "SOURCES = glob([\"App/*\", \"App2/*\",")
            .Replace("projects = [\"App/App.csproj\"], srcs = SOURCES", "projects = [\"App/App.csproj\", \"App2/App2.csproj\"], srcs = SOURCES")
            .Replace("\"App.dll\", \"Exe\"]}", "\"App.dll\", \"Exe\"], \"App2/App2.csproj|net11.0\": [\"App2/bin/Release/net11.0\", \"App2.dll\", \"Exe\"], \"Left/Left.csproj|net11.0\": [\"Left/bin/Release/net11.0\", \"Left.dll\", \"Library\"]}");
        Write(BuildFile, declarations + """
            msbuild_graph_layout(name = "second_delivery", graph = ":app_build", project = "App2/App2.csproj")
            msbuild_graph_layout(name = "second_control", graph = ":whole", project = "App2/App2.csproj")
            msbuild_graph_output(name = "library", graph = ":left_build", path = "Left/bin/Release/net11.0", directory = True)
            msbuild_graph_layout(name = "library_control", graph = ":whole", project = "Left/Left.csproj")
            """);
        void Verify(string edit, int value, params string[] compiled)
        {
            string trace = Path.Combine(Temp, "selected-" + edit + ".json");
            Bazel("build", "//:delivery", "//:control", "//:second_delivery", "//:second_control", "//:library", "//:library_control",
                "--jobs=1", "--execution_log_json_file=" + trace);
            GroupCompilers(edit, trace, compiled, new Dictionary<string, int> { ["app_build"] = 2 });
            if (compiled.Length > 0) VerifyWholeCompile(edit, trace, 5);
            VerifyGroupLayout(edit, "delivery", "control");
            VerifyGroupLayout(edit, "second_delivery", "second_control");
            Check(JsonNode.DeepEquals(InventoryFiles("bazel-bin/library/net11.0"), InventoryFiles("bazel-bin/library_control.layout")),
                edit + " library export paths, bytes or modes differ");
            Check(File.Exists("bazel-bin/library/net11.0/Left.deps.json"), "Selected library lost its runtime metadata");
            foreach (string app in new[] { "delivery.layout/App", "second_delivery.layout/App2" })
                Check(Run(HostDotnet, "bazel-bin/" + app + ".dll").Trim() == value.ToString(), edit + " " + app + " result");
            VerifyGroupPublication("leaf_build", "Leaf", false, false);
            VerifyGroupPublication("left_build", "Left", true);
            VerifyGroupPublication("right_build", "Right", false);
            VerifyGroupPublication("app_build", "App", true);
            VerifyGroupPublication("app_build", "App2", true);
        }
        Verify("selected cold", 2, "leaf_build", "left_build", "right_build", "app_build");
        string reference = Hash("bazel-bin/leaf_build.graph/files/Leaf/obj/Release/net11.0/ref/Leaf.dll");
        string runtime = Hash("bazel-bin/delivery.layout/Leaf.dll");
        Verify("selected no-op", 2);
        Replace("Leaf/Code.cs", "=> 1", "=> 2");
        Verify("selected body", 4, "leaf_build");
        Check(Hash("bazel-bin/leaf_build.graph/files/Leaf/obj/Release/net11.0/ref/Leaf.dll") == reference &&
            Hash("bazel-bin/delivery.layout/Leaf.dll") != runtime, "Selected publication lost the reference boundary or runtime update");
        Replace("Leaf/Code.cs", "{ public", "{ public const int NewValue = 42; public");
        Verify("selected API", 4, "leaf_build", "left_build", "right_build", "app_build");
        Check(Hash("bazel-bin/leaf_build.graph/files/Leaf/obj/Release/net11.0/ref/Leaf.dll") != reference, "Selected API reference stayed stale");
        const string metadata = "bazel-bin/app_build.graph/extras/App/bin/Release/net11.0/App.runtimeconfig.json";
        string digest = Hash(metadata);
        int mode = FileModeBits(metadata);
        string parent = Path.GetDirectoryName(metadata)!;
        Check(new DirectoryInfo(parent).LinkTarget == null, "Repair fixture must own its metadata directory");
        if (OperatingSystem.IsWindows()) Delete(metadata);
        else
        {
            UnixFileMode directoryMode = File.GetUnixFileMode(parent);
            File.SetUnixFileMode(parent, directoryMode | UnixFileMode.UserWrite);
            try { Delete(metadata); }
            finally { File.SetUnixFileMode(parent, directoryMode); }
        }
        Bazel("build", "//:delivery", "//:second_delivery", "//:library", "--jobs=1");
        Check(Hash(metadata) == digest && FileModeBits(metadata) == mode, "Missing selected tree member was not repaired");
        Verify("selected repair", 4);
    }

    private void SelectedGroupPathExports()
    {
        Reset();
        Diamond();
        Write("Extra/Extra.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""");
        Write("Extra/Code.cs", "public static class Extra { public static int Value() => 7; }");
        string declarations = SelectGroupLayouts(GroupBuildDeclarations)
            .Replace("\"msbuild_group_contract\", \"msbuild_project_group\")", "\"msbuild_group_contract\", \"msbuild_project_group\", \"msbuild_graph_output\")")
            .Replace("projects = [\"App/App.csproj\"], framework", "projects = [\"App/App.csproj\", \"Extra/Extra.csproj\"], framework")
            .Replace("glob([\"App/*\"])", "glob([\"App/*\", \"Extra/*\"])")
            .Replace(", compile_membership = True", "");
        Write(BuildFile, declarations + """
            msbuild_graph_output(name = "metadata", graph = ":app_build", path = "App/bin/Release/net11.0/App.deps.json")
            msbuild_graph_output(name = "copy_file", graph = ":app_build", path = "App/bin/Release/net11.0/Right.dll")
            msbuild_graph_output(name = "exact_file", graph = ":app_build", path = "App/bin/Release/net11.0/App.dll")
            msbuild_graph_output(name = "missing_file", graph = ":app_build", path = "App/bin/Release/net11.0/absent.txt")
            msbuild_graph_output(name = "omitted_file", graph = ":app_build", path = "Extra/bin/Release/net11.0/Extra.deps.json")
            msbuild_graph_output(name = "workspace_file", graph = ":app_build", path = "other/file.txt")
            """);
        Bazel("build", "//:metadata", "//:copy_file", "//:exact_file", "//:delivery", "//:control", "--jobs=1");
        VerifyGroupLayout("mixed selected path exports", "delivery", "control");
        VerifyGroupPublication("app_build", "App", true);
        VerifyGroupPublication("app_build", "Extra", false, false);
        foreach ((string export, string file) in new[] { ("metadata", "App.deps.json"), ("copy_file", "Right.dll"), ("exact_file", "App.dll") })
        {
            string expected = "bazel-bin/delivery.layout/" + file;
            string actual = $"bazel-bin/{export}/{file}";
            Check(Hash(actual) == Hash(expected) && FileModeBits(actual) == FileModeBits(expected), export + " bytes or mode differ");
        }
        Contains(Fails("build", "//:missing_file", "--jobs=1"), "Missing graph output: App/bin/Release/net11.0/absent.txt");
        Contains(Fails("build", "//:omitted_file", "--jobs=1"), "Output layout omitted for Extra/Extra.csproj");
        Contains(Fails("build", "//:workspace_file", "--jobs=1"), "No complete workspace output for other/file.txt");

        Replace("App/App.csproj", """<ProjectReference Include="../Right/Right.csproj" />""",
            """<ProjectReference Include="../Right/Right.csproj" Condition="'$(Configuration)' == 'Debug'" />""");
        Replace("App/Code.cs", "Left.Value() + Right.Value()", "Left.Value()");
        Bazel("build", "//:metadata", "//:delivery", "//:control", "--jobs=1");
        VerifyGroupLayout("inactive selected copy", "delivery", "control");
        Check(!File.Exists("bazel-bin/delivery.layout/Right.dll"), "Inactive selected copy leaked into delivery");
        Contains(Fails("build", "//:copy_file", "--jobs=1"), "Missing graph output: App/bin/Release/net11.0/Right.dll");
        Console.WriteLine("Mixed selected path exports matched metadata, exact files and conditional runtime copies");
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
        Reset();
        Write(BuildFile, SelectGroupLayouts(Read(BuildFile)));
        VerifyGroupBuild("locked selected publication", 20, "leaf_build", "left_build", "right_build", "app_build");
        VerifyGroupPublication("leaf_build", "Leaf", false, false);
        VerifyGroupPublication("left_build", "Left", false);
        VerifyGroupPublication("right_build", "Right", false);
        VerifyGroupPublication("app_build", "App", true);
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

    private static void GroupCompilers(string edit, string trace, string[] compiled, IReadOnlyDictionary<string, int>? counts = null)
    {
        var actual = Actions(trace)
            .Where(action => (string?)action["mnemonic"] == "MSBuildGraph" && (bool?)action["cacheHit"] != true)
            .Select(action => action["targetLabel"]!.ToString().Split(':').Last())
            .Where(name => name != "whole").Order(StringComparer.Ordinal).ToArray();
        Check(actual.SequenceEqual(compiled.Order(StringComparer.Ordinal)),
            $"{edit} compiled [{string.Join(", ", actual)}], expected [{string.Join(", ", compiled)}]");
        foreach (string graph in actual)
        {
            Check((int?)Json($"bazel-bin/{graph}.graph/report.json")["compilerTasks"] == (counts?.GetValueOrDefault(graph, 1) ?? 1), $"{edit} compiler count for {graph}");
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
