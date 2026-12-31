internal sealed partial class Scenario
{
    private enum DiamondVariant { Standard, TwoApps, MixedOutputs, SharedSource, DirectReferences, Recovery, Independent }

    private static string DiamondBuild(DiamondVariant variant = DiamondVariant.Standard, bool selected = false,
        bool inlineRestore = false, string? package = null)
    {
        bool second = variant == DiamondVariant.TwoApps;
        bool mapped = variant == DiamondVariant.DirectReferences;
        bool recovery = variant is DiamondVariant.Recovery or DiamondVariant.Independent;
        var build = new BuildFileBuilder();
        build.Load("graph", "graph_binary", "graph_layout", "graph_output", "project_group");
        build.Add("""load("@rules_msbuild//msbuild/testing:defs.bzl", "msbuild_contract")""");
        if (package != null)
        {
            build.Load("nuget_package", "package_lock");
            build.Add(package);
            build.Add("""msbuild_package_lock(name = "lock", packages = [":number"])""");
        }

        string apps = build.DiamondGroups(variant);
        string controlRestore = package == null ? "" : ", cache_restore = False";
        string settings = package != null ? """package_lock = ":lock", mappings = "mappings.json" """ :
            mapped ? """qualification = "none", mappings = "mappings.json" """ : "qualification = \"none\"";
        string scoped = package != null || mapped || variant == DiamondVariant.MixedOutputs ? settings : "qualification = \"membership\"";
        build.Add($"""msbuild_contract(name = "scoped", group = ":app", {scoped})""");
        string split = inlineRestore ? "split_outputs = True, cache_restore = False" : "split_outputs = True";
        foreach (var group in new[] { "leaf", "left", "right", "app" })
        {
            string layouts = group == "app" ? apps : group == "left" && second ? """["Left/Left.csproj"]""" : "[]";
            string selection = selected ? $", output_layouts = {layouts}" : "";
            string deps = group == "leaf" ? "" : group == "app" ?
                """, external_projects = [":left_build", ":right_build"]""" : """, external_projects = [":leaf_build"]""";
            build.Add($"""msbuild_graph(name = "{group}_build"{selection}, contract = ":scoped", group = ":{group}", {split}{deps})""");
        }

        string extra = variant switch
        {
            DiamondVariant.Recovery or DiamondVariant.Independent => ", \"Independent/*\", \"Extra/*\"",
            DiamondVariant.SharedSource => ", \"Common/*\"",
            DiamondVariant.TwoApps => ", \"App2/*\"",
            _ => "",
        };
        string allowEmpty = recovery ? ", allow_empty = True" : "";
        build.Add($"""SOURCES = glob(["App/*", "Leaf/*", "Left/*", "Right/*"{extra}]{allowEmpty})""");
        var outputs = new Dictionary<string, string[]> { ["App/App.csproj|net11.0"] = ["App/bin/Release/net11.0", "App.dll", "Exe"] };
        if (second)
        {
            outputs["App2/App2.csproj|net11.0"] = ["App2/bin/Release/net11.0", "App2.dll", "Exe"];
            outputs["Left/Left.csproj|net11.0"] = ["Left/bin/Release/net11.0", "Left.dll", "Library"];
        }
        if (variant == DiamondVariant.Independent)
        {
            apps = """["App/App.csproj", "Independent/Independent.csproj"]""";
            outputs["Independent/Independent.csproj|net11.0"] = ["Independent/bin/Release/net11.0", "Independent.dll", "Library"];
        }
        build.Add($$"""
            msbuild_contract(name = "whole_contract", projects = {{apps}}, srcs = SOURCES, {{settings}})
            msbuild_graph(name = "whole", contract = ":whole_contract", srcs = SOURCES{{controlRestore}}, project_outputs = {{JsonSerializer.Serialize(outputs)}})
            msbuild_graph_layout(name = "control", graph = ":whole", project = "App/App.csproj")
            msbuild_graph_layout(name = "delivery", graph = ":app_build", project = "App/App.csproj")
            msbuild_graph_binary(name = "program", graph = ":app_build", project = "App/App.csproj")
            msbuild_graph(name = "missing", contract = ":scoped", group = ":app", {{split}}, external_projects = [":left_build"])
            msbuild_contract(name = "leaf_sync", group = ":leaf", {{settings}})
            msbuild_graph(name = "other_leaf", contract = ":leaf_sync", {{split}})
            msbuild_graph(name = "independent_left", contract = ":scoped", group = ":left", {{split}}, external_projects = [":other_leaf"])
            """);
        return build.ToString();
    }

    private void AssertReferenceBoundaryEdit(Action<string, int, string[]> verify, string body,
        string? noOp = null, string? api = null, bool checkBinary = false)
    {
        const string reference = "bazel-bin/leaf_build.graph/files/Leaf/obj/Release/net11.0/ref/Leaf.dll";
        const string runtime = "bazel-bin/delivery.layout/Leaf.dll";
        string original = Hash(reference), implementation = Hash(runtime);
        if (noOp != null) verify(noOp, 2, []);
        Replace(LeafCode, "=> 1", "=> 2");
        verify(body, 4, ["leaf_build"]);
        if (checkBinary) Check(BazelStdout("run", "//:program", "--jobs=1").Trim() == "4", "Stale grouped binary");
        Check(Hash(reference) == original && Hash(runtime) != implementation, $"{body}: changed reference or stale runtime");
        if (api == null) return;
        Replace(LeafCode, "{ public", "{ public const int NewValue = 42; public");
        verify(api, 4, ["leaf_build", "left_build", "right_build", "app_build"]);
        Check(Hash(reference) != original, $"{api}: stale reference assembly");
    }

    public void GroupBuilds()
    {
        Diamond();
        Write(BuildFile, DiamondBuild());
        VerifyGroupBuild("cold", 2, "leaf_build", "left_build", "right_build", "app_build");
        VerifyGroupPublication("leaf_build", "Leaf", true, false);
        VerifyGroupPublication("left_build", "Left", true);
        VerifyGroupPublication("right_build", "Right", true);
        VerifyGroupPublication("app_build", "App", true);
        AssertReferenceBoundaryEdit(VerifyGroupBuild, "private body", "no-op", "public API", checkBinary: true);
        Contains(Fails("build", "//:missing", "--jobs=1"), "Missing direct external project group builds");
        Bazel("build", "//:independent_left", "--jobs=1");
        VerifyGroupPublication("independent_left", "Left", true);
        Replace(BuildFile, """name = "leaf_sync",""", """name = "leaf_sync", configuration = "Debug",""");
        Contains(Fails("build", "//:independent_left", "--nobuild"), "matching configuration");

        Replace(BuildFile, """name = "right", projects""", """name = "right", assembly_names = {"Right/Right.csproj": "left"}, projects""");
        Contains(Fails("build", "//:app_build", "--jobs=1"), "Split group contracts require distinct assembly names");
        Write(BuildFile, DiamondBuild());

        Replace(BuildFile, "qualification = \"membership\"", "qualification = \"none\"");
        Replace("App/App.csproj", """<ProjectReference Include="../Right/Right.csproj" />""",
            """<ProjectReference Include="../Right/Right.csproj" Condition="'$(Configuration)' == 'Debug'" />""");
        Replace("App/Code.cs", "Left.Value() + Right.Value()", "Left.Value()");
        Bazel("build", "//:delivery", "//:control", "--jobs=1");
        Check(!File.Exists("bazel-bin/delivery.layout/Right.dll"), "Inactive group leaked its runtime implementation");
        VerifyGroupLayout("Inactive edge", "delivery", "control");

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
        Write(BuildFile, DiamondBuild(DiamondVariant.TwoApps, selected: true) + """
            msbuild_graph_layout(name = "second_delivery", graph = ":app_build", project = "App2/App2.csproj")
            msbuild_graph_layout(name = "second_control", graph = ":whole", project = "App2/App2.csproj")
            msbuild_graph_output(name = "library", graph = ":left_build", path = "Left/bin/Release/net11.0", directory = True)
            msbuild_graph_layout(name = "library_control", graph = ":whole", project = "Left/Left.csproj")
            """);
        void Verify(string edit, int value, params string[] compiled)
        {
            var trace = Trace(Path.Combine(Temp, "selected-" + edit + ".json"), "build", "//:delivery", "//:control",
                "//:second_delivery", "//:second_control", "//:library", "//:library_control", "--jobs=1");
            GroupCompilers(edit, trace, compiled, new Dictionary<string, int> { ["app_build"] = 2 });
            if (compiled.Length > 0) VerifyWholeCompile(edit, trace, 5);
            VerifyGroupLayout(edit, "delivery", "control");
            VerifyGroupLayout(edit, "second_delivery", "second_control");
            AssertTreeParity("bazel-bin/library/net11.0", "bazel-bin/library_control.layout", TreeComparison.BuildProducts);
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
        AssertReferenceBoundaryEdit(Verify, "selected body", "selected no-op", "selected API");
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
        Write(BuildFile, DiamondBuild(DiamondVariant.MixedOutputs, selected: true) + """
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
        Write(BuildFile, DiamondBuild(DiamondVariant.DirectReferences));
        VerifyGroupBuild("direct references with automatic Restore", 2, "leaf_build", "left_build", "right_build", "app_build");
        bool Portable() => Json("bazel-bin/app_build.graph/report.json")["partitionRestore"]!.GetValue<bool>();
        Check(Portable() == !OperatingSystem.IsWindows(), "Unexpected automatic Restore mode for direct references");
        AssertReferenceBoundaryEdit(VerifyGroupBuild, "direct references after a private edit");

        Write(BuildFile, DiamondBuild(DiamondVariant.DirectReferences, inlineRestore: true));
        Replace("Leaf/Code.cs", "=> 2", "=> 3");
        VerifyGroupBuild("direct references with in-action Restore", 6,
            OperatingSystem.IsWindows() ? ["leaf_build"] : ["leaf_build", "left_build", "right_build", "app_build"]);
        Check(!Portable(), "cache_restore=False should restore during Build");
    }

    public void LockedGroupBuilds()
    {
        Diamond();
        const string package = "Scoped.Build.Fixture";
        const string leaf = "Leaf/Leaf.csproj";
        string feed = Path.Combine(Scratch, "feed");
        Directory.CreateDirectory(feed);
        void Declare(string version, int value)
        {
            PackGroupPackage(package, version, feed, value);
            RestoreLockFiles(version, feed, [AppProject, leaf, LeftProject, RightProject]);
            Write(BuildFile, LockedBuild(version));
        }
        string LockedBuild(string version, bool selected = false) => DiamondBuild(selected: selected,
            package: NugetArchive("number", package, version, $"packages/{package}.{version}.nupkg"));

        Replace(leaf, "</Project>", $"""
            <ItemGroup><PackageReference Include="{package}" Version="1.0.0" /></ItemGroup></Project>
            """);
        Write("Leaf/Code.cs", "public static class Leaf { public static int Value() => Number.Value(); }");
        Write("mappings.json", """{"projectDefaults":{"referenceBoundary":true,"properties":{"DisableTransitiveProjectReferences":"true"}}}""");
        Declare("1.0.0", 7);
        VerifyGroupBuild("locked cold", 14, "leaf_build", "left_build", "right_build", "app_build");
        bool Portable() => Json("bazel-bin/app_build.graph/report.json")["cachedPackageRestore"]!.GetValue<bool>();
        Check(Portable() == !OperatingSystem.IsWindows(), "Unexpected automatic Restore mode for grouped packages");
        Replace("Leaf/Code.cs", "=> Number.Value()", "=> Number.Value() + 1");
        VerifyGroupBuild("locked private body", 16, "leaf_build");
        Replace(leaf, "Version=\"1.0.0\"", "Version=\"2.0.0\"");
        Declare("2.0.0", 9);
        VerifyGroupBuild("locked package update", 20, "leaf_build", "left_build", "right_build", "app_build");
        Check(Portable() == !OperatingSystem.IsWindows(), "Unexpected Restore mode after a package update");
        Reset();
        Write(BuildFile, LockedBuild("2.0.0", selected: true));
        VerifyGroupBuild("locked selected publication", 20, "leaf_build", "left_build", "right_build", "app_build");
        VerifyGroupPublication("leaf_build", "Leaf", false, false);
        VerifyGroupPublication("left_build", "Left", false);
        VerifyGroupPublication("right_build", "Right", false);
        VerifyGroupPublication("app_build", "App", true);
        Bazel("build", "//:independent_left", "--nobuild");
        Append(BuildFile, """msbuild_package_lock(name = "other_lock", packages = [":number"])""" + "\n");
        Replace(BuildFile, """group = ":leaf", package_lock = ":lock",""", """group = ":leaf", package_lock = ":other_lock",""");
        Contains(Fails("build", "//:independent_left", "--nobuild"), "matching package locks");
    }

    private void VerifyGroupBuild(string edit, int expected, params string[] compiled)
    {
        var trace = Trace(Path.Combine(Temp, "group-builds.json"), "build", "//:delivery", "//:control", "--jobs=1");
        GroupCompilers(edit, trace, compiled);
        if (compiled.Length > 0)
            VerifyWholeCompile(edit, trace, 4);
        VerifyGroupLayout(edit, "delivery", "control");
        Check(Run(HostDotnet, "bazel-bin/delivery.layout/App.dll").Trim() == expected.ToString(), edit + " result");
    }

    private static void GroupCompilers(string edit, ExecutionTrace trace, string[] compiled, IReadOnlyDictionary<string, int>? counts = null)
    {
        var actual = trace.ExecutedTargets("MSBuildGraph")
            .Where(name => name != "whole").Order(StringComparer.Ordinal).ToArray();
        Check(actual.SequenceEqual(compiled.Order(StringComparer.Ordinal)),
            $"{edit} compiled [{string.Join(", ", actual)}], expected [{string.Join(", ", compiled)}]");
        foreach (string graph in actual)
        {
            Check((int?)Json($"bazel-bin/{graph}.graph/report.json")["compilerTasks"] == (counts?.GetValueOrDefault(graph, 1) ?? 1), $"{edit} compiler count for {graph}");
        }
        Console.WriteLine($"{edit} compiled [{string.Join(", ", actual)}]");
    }

    private static void VerifyWholeCompile(string edit, ExecutionTrace trace, int count)
    {
        var whole = trace.For("MSBuildGraph").Where(action => action["targetLabel"]!.ToString().EndsWith(":whole", StringComparison.Ordinal)).ToArray();
        Check(whole.Length == 1 && (bool?)whole[0]["cacheHit"] != true, edit + " did not run the whole-graph control");
        int? actual = (int?)Json("bazel-bin/whole.graph/report.json")["compilerTasks"];
        Check(actual == count, $"{edit} whole graph ran {actual} compilers, expected {count}");
    }

    private static void VerifyGroupLayout(string edit, string actual, string control)
    {
        Console.WriteLine($"{edit}: comparing {actual} with {control}");
        AssertTreeParity($"bazel-bin/{actual}.layout", $"bazel-bin/{control}.layout", TreeComparison.BuildProducts);
    }
}
