internal sealed partial class Scenario
{
    private void PrepareTraversalContracts()
    {
        // Resolve the SDK through global.json and the standard lock workflow.
        Write(ModuleFile, Read(ModuleFile).Split("http_file =")[0]);
        Delete(DirectoryProps, "mappings.json", "import-state.xml");
        Write("NuGet.Config", FeedXml);
        const string entries = """projects=["dirs.proj"]""";
        var manifest = UpdatePackages(entries);
        Check(PackageVersions(manifest).Contains("Microsoft.Build.Traversal/4.1.82"), "Missing Traversal SDK inventory");
        Check(manifest["lockFiles"]!.AsArray().Select(path => path!.ToString()).ToHashSet().IsSupersetOf(
            ["packages.lock.json", "src/packages.lock.json", "src/App/packages.lock.json", "src/Library/packages.lock.json", "tests/Tests/packages.lock.json"]),
            "Missing Traversal coordinator or leaf locks");
        DeclarePackageSync(entries);
    }

    private void TraversalContracts()
    {
        PrepareTraversalContracts();
        Append(BuildFile, """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_contract", "msbuild_graph", "msbuild_graph_binary")
            msbuild_contract(name="contract", projects=["dirs.proj"], package_lock="@nuget//:packages",
                srcs=["dirs.proj", "global.json", "NuGet.Config", "packages.lock.json"] + glob(["src/**", "tests/**"]))
            msbuild_graph(name="graph", contract=":contract")
            msbuild_graph(name="fresh", contract=":contract", cache_restore=False, managed_sdk=False)
            msbuild_graph(name="published", contract=":contract", target="Publish")
            msbuild_graph_binary(name="app", graph=":graph", project="src/App/App.csproj")
            msbuild_graph_binary(name="published_app", graph=":published", project="src/App/App.csproj")
            """);
        string trace = Path.Combine(Temp, "traversal-actions.json");
        Bazel("build", "//:graph", "//:fresh", "--jobs=1", "--disk_cache=", "--remote_cache=", "--execution_log_json_file=" + trace);
        var actions = Actions(trace);
        bool Managed(string name) => actions.Single(action => (string?)action["mnemonic"] == "MSBuildGraph" &&
            (string?)action["targetLabel"] == "//:" + name)["environmentVariables"]!.AsArray()
            .Any(variable => (string?)variable!["name"] == "RULES_MSBUILD_GRAPH_MANAGED_SDK");
        Check(Managed("graph") && !Managed("fresh"), "Unexpected Traversal SDK selection");
        var products = TraversalProducts(GraphWorkspace);
        Check(products.Length > 0 && products.SequenceEqual(TraversalProducts("bazel-bin/fresh.graph/workspace")),
            "Cached Traversal products differ from fresh Restore");
        Check((bool?)Json(GraphReport)["cachedPackageRestore"] == true, "Expected cached Traversal Restore");
        foreach (string project in new[] { TRoot, TNested, TLibrary })
        {
            string obj = Path.Combine("bazel-bin/graph_restore.restore", Path.GetDirectoryName(project)!, "obj");
            Check(File.Exists(Path.Combine(obj, "project.assets.json")), "Missing Restore assets for " + project);
        }
        WorkerRun(1, flags: ["--jobs=1"]);
        WorkerRun(1, name: "published_app", flags: ["--jobs=1"]);
    }
}
