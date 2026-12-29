internal sealed partial class Scenario
{
    private string[] PackageOptions() => Env("SDK_WEB_CACHE_URL") is { Length: > 0 } url
        ? ["--disk_cache=", "--remote_cache=" + url, "--remote_cache_async=false", "--remote_download_outputs=all"]
        : ["--disk_cache=", "--remote_cache="];

    // Prime the same archive cache the relocated, offline build will read.
    private void PreparePackageCache()
    {
        const string cache = "RULES_MSBUILD_TEST_REPOSITORY_CACHE";
        if (Env(cache) == "") Environment.SetEnvironmentVariable(cache, Scratch + "/repository-cache");
    }

    private void RecoverPackages(string[] files, string[] command, Action<string> verify, params (string, int)[] hits)
    {
        Shutdown();
        var cache = Env("RULES_MSBUILD_TEST_REPOSITORY_CACHE");
        string recovery = Scratch + "/recovery", log = Temp + "/recovery.execution.json";
        foreach (var file in files.Concat(["MODULE.bazel", "MODULE.bazel.lock", "BUILD.bazel", "global.json", "NuGet.Config",
            "mappings.json", Inventory, Contract, "graph.generated.bzl"]))
            Copy(file, Path.Combine(recovery, file));
        In(recovery, () =>
        {
            string output = Run(Env("BIT_BAZEL_BINARY"), ["--batch", "--ignore_all_rc_files", "--output_base=" + Scratch + "/recovered",
                ..command, "--lockfile_mode=error", "--repository_disable_download", "--repository_cache=" + cache, "--execution_log_json_file=" + log]);
            verify(output);
            if (Env("SDK_WEB_CACHE_URL") != "") RemoteHits(log, hits);
        });
    }

    private static HashSet<string> PackageVersions(JsonNode manifest) =>
        manifest["packages"]!.AsArray().Select(p => p!["id"] + "/" + p["version"]).ToHashSet();

    private void NugetGraph()
    {
        PreparePackageCache();
        File.Move("BUILD.template", "BUILD.bazel");
        string original = Read(LibraryProject);
        Replace(LibraryProject, "</Project>", """
            <ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
              <None Include="Library.cs" Condition="$([MSBuild]::VersionLessThan('$(TargetFrameworkVersion)', '11.0'))" />
            </ItemGroup>
            </Project>
            """);
        Check(PackageVersions(UpdatePackages()).IsSupersetOf(["Newtonsoft.Json/12.0.3", "Newtonsoft.Json/13.0.3",
            "Microsoft.CodeAnalysis.NetAnalyzers/9.0.0", "Microsoft.Extensions.Options/10.0.0"]), Inventory);
        var deps = Json(LibraryLock)["dependencies"]!;
        Check((string?)deps[".NETStandard,Version=v2.1"]![PackageId]!["resolved"] == "12.0.3"
            && (string?)deps["net10.0"]![PackageId]!["resolved"] == "13.0.3", LibraryLock);
        Check((string?)Json("App/packages.lock.json")["dependencies"]!["net10.0"]!["Microsoft.Extensions.Options"]!["type"] == "Transitive", "Options transitiveness");
        Write(LibraryProject, original);
        Write("mappings.json", """{"projectDefaults":{"referenceBoundary":true}}""");
        DeclarePackageSync("""projects=["App/App.csproj","Library/Library.csproj"], package_inputs=[".editorconfig"], resolve_references=True, mappings="mappings.json" """);
        PackageSync(false);
        DeclarePackageTest("build", "App/App.csproj");
        var options = PackageOptions();
        string[] test = ["test", "//:test", ..options, "--test_output=all"];
        const string pass = "PASS: central versions, transitive Options";
        Contains(Bazel(test), pass);
        foreach (string tfm in new[] { "netstandard2.1", "net10.0" })
            Check(File.Exists($"bazel-bin/build.graph/workspace/Library/bin/Release/{tfm}/Library.dll"), tfm);
        Check(Json(Contract)["DefinitionDigests"]!["Directory.Packages.props"] != null, "Missing central definitions");
        const string source = "Library/Library.cs", signature = "    public static string Value()";
        var code = Read(source);
        Replace(source, signature, "    public string BadAnalyzerMember() => \"bad\";\n" + signature);
        string[] build = ["build", "//:build", ..options];
        Contains(Fails(build), "CA1822");
        Replace(".editorconfig", "severity = error", "severity = none");
        Bazel(build);
        Replace(".editorconfig", "severity = none", "severity = error");
        Contains(Fails(build), "CA1822");
        Write(source, code);
        Bazel(["test", "//:test", ..options, "--test_output=errors"]);
        Bazel("run", "//:sync", "--", "--check");
        RecoverPackages(["App", "Library", "Directory.Packages.props", ".editorconfig"], test, output => Contains(output, pass), ("MSBuildGraph", 1));
    }

    private void NugetSdks()
    {
        PreparePackageCache();
        const string props = "Directory.Build.props", global = "global.json";
        var mappings = Json("mappings.json");
        mappings["projectDefaults"]!["properties"] = new JsonObject { ["QualificationIdentity"] = Guid.NewGuid().ToString("N") };
        Save("mappings.json", mappings);
        var config = Json(global);
        config["msbuild-sdks"]!["RulesMSBuild.Unused.Sdk"] = "99.0.0";
        Save(global, config);
        Write("MODULE.bazel", Read("MODULE.bazel").Split("http_file =")[0]);
        Replace(props, "<RestoreSources>$(MSBuildThisFileDirectory).package-source</RestoreSources>", "");
        Replace(props, "<RestorePackagesPath>$(MSBuildThisFileDirectory).nuget</RestorePackagesPath>", "");
        Write("NuGet.Config", FeedXml);
        ReferenceJson(LibraryProject, "12.0.3");
        ReferenceJson("Consumer/Consumer.csproj", "13.0.3");
        const string dirs = """projects=["dirs.proj"]""";
        var manifest = UpdatePackages(dirs);
        var versions = PackageVersions(manifest);
        Check(versions.IsSupersetOf(["Microsoft.Build.Traversal/4.1.82", "Microsoft.Build.NoTargets/3.7.0", "Newtonsoft.Json/12.0.3", "Newtonsoft.Json/13.0.3"])
            && !versions.Any(p => p.StartsWith("RulesMSBuild.Unused.Sdk/", StringComparison.Ordinal)), Inventory);
        Check(manifest["lockFiles"]!.AsArray().Select(p => (string?)p).ToHashSet().IsSupersetOf([LibraryLock, "packages.lock.json"]), "Coordinator and child locks");
        DeclarePackageSync(dirs + """, mappings="mappings.json" """);
        PackageSync();
        Append("BUILD.bazel", """
            load(":graph.generated.bzl", "app_graph")
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_output")
            app_graph(name="graph", linux_stable_paths=True)
            msbuild_graph_output(name="proof", graph=":graph", path="Utility/out/proof.txt")

            """);
        string[] build = ["build", "//:proof", "--strategy=MSBuildGraph=linux-sandbox", ..PackageOptions()];
        Bazel(build);
        const string proof = GraphWorkspace + "/Utility/out/proof.txt";
        Check(File.ReadLines(proof).First() == "42" && Hash(proof) == Hash(GraphWorkspace + "/Consumer/bin/Release/net10.0/proof.txt"), proof);
        var contract = Read(Contract);
        Replace(LibraryProject, "12.0.3", "13.0.3");
        RejectSync("NU1004");
        Replace(LibraryProject, "13.0.3", "12.0.3");
        var original = Read(props);
        Replace(props, "</PropertyGroup>", "<RestoreRecursive>false</RestoreRecursive></PropertyGroup>");
        RejectUpdate("existing locks were left unchanged");
        Write(props, original);
        Replace(global, "3.7.0", "99.0.0");
        Contains(Fails("run", "//:sync"), "Microsoft.Build.NoTargets");
        RejectUpdate("existing locks were left unchanged");
        Check(Read(Contract) == contract, Contract);
        config["msbuild-sdks"]!["Microsoft.Build.NoTargets"] = "3.7.56";
        Save(global, config);
        Replace("Empty/Empty.csproj", "3.7.0", "3.7.56");
        versions = PackageVersions(UpdatePackages());
        PackageSync();
        Bazel(build);
        Check(versions.Contains("Microsoft.Build.NoTargets/3.7.56") && !versions.Contains("Microsoft.Build.NoTargets/3.7.0"), Inventory);
        Check(!JsonNode.DeepEquals(JsonNode.Parse(contract)!["PackageDigests"], Json(Contract)["PackageDigests"]), "Package key unchanged");
        Check((int)Json("bazel-bin/graph.graph/report.json")["evaluatedProjects"]! >= 3, "Traversal graph");
        var products = FileHashes(GraphWorkspace).ToArray();
        RecoverPackages(["Library", "Consumer", "Utility", "Empty", "dirs.proj", props, "packages.lock.json"], build,
            _ => Check(products.SequenceEqual(FileHashes(GraphWorkspace)), "Recovered products"), ("MSBuildGraph", 1), ("MSBuildGraphRestore", 1));
    }

    private void NugetUpdate()
    {
        const string web = "Web/packages.lock.json", props = "Directory.Build.props";
        var manifest = UpdatePackages();
        var locks = manifest["lockFiles"]!.AsArray();
        Check((string?)manifest["generatedBy"] == "RulesMSBuild.NuGetUpdate" && manifest["packages"]!.AsArray().Count >= 2 && locks.Count >= 5, Inventory);
        Check(!Directory.EnumerateDirectories(".").Any(p => Directory.Exists(Path.Combine(p, "obj")) || Directory.Exists(Path.Combine(p, "bin"))), "Leaked package intermediates");
        var native = Json(web);
        var archive = manifest["packages"]!.AsArray().First(p => (string?)p!["id"] == PackageId)!;
        var dependency = native["dependencies"]!["net10.0"]![PackageId]!;
        Check(dependency["contentHash"]!.ToString() != archive["archiveSha512"]!.ToString(), "Signed archive hash");
        Replace("MODULE.bazel", "nuget.lock(", "nuget.lock(extract={\"json_assets\":\"Newtonsoft.Json/" + archive["version"] + "\"},");
        Replace("MODULE.bazel", "use_repo(nuget, \"nuget\")", "use_repo(nuget, \"nuget\", \"json_assets\")");
        Append(BuildFile, """
            msbuild_sync(name="sync", projects=["Web/Web.csproj","Tests/Tests.csproj"], mappings="mappings.json", package_lock="@nuget//:packages")
            """);
        string sync = Temp + "/sync-actions.json", graph = Temp + "/graph-actions.json";
        Bazel("run", "//:sync", "--remote_cache=", "--disk_cache=", "--execution_log_json_file=" + sync);
        Bazel("run", "//:sync", "--", "--check");
        Bazel("build", "@json_assets//:package/lib/net6.0/Newtonsoft.Json.dll", "--repository_disable_download");
        var contract = Json(Contract);
        foreach (var path in locks.Select(n => n!.ToString()))
            Check(contract["DefinitionDigests"]![path] != null && contract["SharedInputs"]!.AsArray().Any(n => (string?)n == path), path);
        Bazel("test", "//:tests", "//:web_test", "//:published_test", "--remote_cache=", "--disk_cache=", "--test_output=errors", "--execution_log_json_file=" + graph);
        Bazel("build", "//:contract");
        Check(Hash(Contract) == Hash("bazel-bin/contract.sync-prepared/" + Contract), "Build contract differs from explicit sync");
        Check(!File.Exists("bazel-bin/contract.sync-prepared/graph.generated.bzl"), "Locked contract emitted a Starlark sidecar");
        foreach (var (file, count) in new[] { (sync, 1), (graph, 0) })
        {
            var actions = Actions(file).Select(a => (string?)a["mnemonic"]).ToArray();
            Check(actions.Count(n => n == "MSBuildNugetValidate") == count && !actions.Contains("MSBuildNugetExtract"), file);
        }
        var before = Read(props);
        Replace(props, "</Project>", """<ItemGroup><PackageReference Include="RulesMSBuild.NonexistentQualificationPackage" Version="999.0.0"/></ItemGroup></Project>""");
        RejectUpdate("existing locks were left unchanged", web);
        Write(props, before);
        before = Read(web);
        dependency["contentHash"] = new string('A', 86) + "==";
        Save(web, native);
        RejectSync("NU1403");
        Write(web, before);
        Bazel("run", "//:sync", "--", "--check");
        before = Read(Inventory);
        manifest["packages"]![0]!["sha256"] = "bad";
        Save(Inventory, manifest);
        Contains(Fails("build", "@nuget//:packages"), "requires a lowercase SHA256");
        Write(Inventory, before);
    }
}
