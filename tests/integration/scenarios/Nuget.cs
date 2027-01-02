internal sealed partial class Scenario
{
    private const string FeedXml = """<configuration><packageSources><clear/><add key="nuget.org" value="https://api.nuget.org/v3/index.json"/></packageSources></configuration>""";
    private const string Inventory = "nuget.lock.json", LibraryLock = "Library/packages.lock.json";
    private const string LibraryProject = "Library/Library.csproj", PackageId = "Newtonsoft.Json";
    private const string Pair = """projects=["App/App.csproj","Tests/Tests.csproj"]""";
    private const string MappedPair = Pair + """, mappings="mappings.json" """;

    private void ReferenceJson(string project, string version) =>
        Replace(project, "</Project>", $"""<ItemGroup><PackageReference Include="Newtonsoft.Json" Version="{version}" /></ItemGroup></Project>""");

    private JsonNode UpdatePackages(string? settings = null)
    {
        if (settings != null)
            Write("BUILD.bazel", $"""
                load("@rules_msbuild//msbuild:defs.bzl", "msbuild_nuget_update")
                msbuild_nuget_update(name="update_packages", {settings})

                """);
        string cache = Path.Combine(Scratch, "nuget-http");
        Bazel("run", "//:update_packages", "--", "--http-cache", cache);
        Bazel("run", "//:update_packages", "--", "--check", "--http-cache=" + cache);
        return Json(Inventory);
    }

    private void DeclarePackageSync(string settings)
    {
        Append("MODULE.bazel", """

            nuget = use_extension("@rules_msbuild//msbuild:extensions.bzl", "nuget")
            nuget.lock(name="nuget", lockfile="//:nuget.lock.json")
            use_repo(nuget, "nuget")

            """);
        Append("BUILD.bazel", $"""

            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_sync")
            msbuild_sync(name="sync", {settings}, package_lock="@nuget//:packages")

            """);
    }

    private void PackageSync(bool check = true)
    {
        Bazel("run", "//:sync");
        if (check) Bazel("run", "//:sync", "--", "--check");
    }

    private void DeclarePackageTest(string name = "graph", string project = "Tests/Tests.csproj") =>
        Append("BUILD.bazel", $"""

            load(":graph.generated.bzl", "app_graph")
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_test")
            app_graph(name="{name}")
            msbuild_graph_test(name="test", graph=":{name}", project="{project}")

            """);

    private void RejectUpdate(string diagnostic, params string[] preserved)
    {
        var before = preserved.Prepend(Inventory).ToDictionary(path => path, path => Hash(path));
        Contains(Fails("run", "//:update_packages"), diagnostic);
        foreach (var (path, hash) in before) Check(Hash(path) == hash, $"Failed update modified {path}");
    }

    private void RejectSync(string diagnostic)
    {
        string before = Hash(Contract);
        Contains(Fails("run", "//:sync"), diagnostic);
        Check(Hash(Contract) == before, "Failed sync changed contract");
    }

    public void NugetConfigured()
    {
        Write("NuGet.Config", FeedXml);
        Replace(LibraryProject, "<TargetFramework>net11.0</TargetFramework>", "<TargetFrameworks>netstandard2.1;net11.0</TargetFrameworks><LangVersion>latest</LangVersion>");
        Replace(LibraryProject, "</Project>", """<ItemGroup><PackageReference Include="Newtonsoft.Json" Version="$(PackageVersion)" Condition="'$(RoundTrip)' == 'a;b'" /></ItemGroup></Project>""");
        var mappings = JsonNode.Parse("""
            {
              "projectDefaults":{"properties":{"PackageVersion":"12.0.3","RoundTrip":"a;b","RestoreUseStaticGraphEvaluation":"false"}},
              "entryProperties":{"App/App.csproj":{"PackageVersion":"13.0.3"},"Tests/Tests.csproj":{"PackageVersion":"13.0.3"}}
            }
            """)!;
        Save("mappings.json", mappings);
        const string settings = MappedPair + """, framework="net11.0" """;
        var m = UpdatePackages(settings);
        Contains(Fails("run", "//:update_packages", "--", "--http-cache", Scratch, "--no-http-cache"),
            "Choose exactly one of --http-cache <directory> or --no-http-cache");
        Check((string?)m["properties"]!["PackageVersion"] == "12.0.3" && (string?)m["properties"]!["TargetFramework"] == "net11.0", "Configured defaults");
        Check(m["packages"]!.AsArray().Where(p => (string?)p!["id"] == PackageId).Select(p => (string?)p!["version"]).ToHashSet().SetEquals(["13.0.3"]), "Entry override");
        var locks = Json(LibraryLock)["dependencies"]!.AsObject();
        Check(locks.Count == 2 && new[] { ".NETStandard,Version=v2.1", "net11.0" }.All(tfm => (string?)locks[tfm]![PackageId]!["resolved"] == "13.0.3"), "All-framework lock");
        DeclarePackageSync(settings);
        PackageSync();
        DeclarePackageTest();
        Bazel(["test", "//:test", .. CacheFlags(), "--test_output=errors"]);
        var entry = mappings["entryProperties"]!["Tests/Tests.csproj"]!;
        entry["PackageVersion"] = "12.0.3";
        Save("mappings.json", mappings);
        RejectUpdate("Conflicting configured NuGet locks", LibraryLock, Contract);
        entry["RestoreLockedMode"] = "false";
        Save("mappings.json", mappings);
        RejectUpdate("Reserved, ambiguous or conflicting");
    }

    public void NugetSharedProjects()
    {
        Write("NuGet.Config", FeedXml);
        Write("Directory.Build.targets", """<Project><Target Name="CheckBoundSdk" BeforeTargets="BeforeBuild"><Error Condition="$([MSBuild]::NormalizeDirectory('$(NetCoreSdkRoot)')) != $([MSBuild]::NormalizeDirectory('$(MSBuildBinPath)'))" Text="Selected SDK directory was not bound"/></Target></Project>""");
        var documents = new JsonObject { ["Directory.Build.targets"] = new JsonObject { ["sha256"] = Hash("Directory.Build.targets"), ["targets"] = new JsonArray("CheckBoundSdk") } };
        Save("mappings.json", new JsonObject { ["projectDefaults"] = new JsonObject { ["documents"] = documents } });
        Write("Directory.Build.props", "<Project><PropertyGroup><BaseIntermediateOutputPath>obj/$(MSBuildProjectName)/</BaseIntermediateOutputPath><BaseOutputPath>bin/$(MSBuildProjectName)/</BaseOutputPath><DefaultItemExcludes>$(DefaultItemExcludes);obj/**;bin/**</DefaultItemExcludes></PropertyGroup></Project>");
        ReferenceJson(LibraryProject, "12.0.3");
        void Add(string name)
        {
            Write($"Library/{name}.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup></Project>""");
            Replace("App/App.csproj", "</Project>", $"""<ItemGroup><ProjectReference Include="../Library/{name}.csproj"/></ItemGroup></Project>""");
        }
        Add("Other");
        ReferenceJson("Library/Other.csproj", "13.0.3");
        var manifest = UpdatePackages(MappedPair);
        foreach (var (name, version) in new[] { ("Library", "12.0.3"), ("Other", "13.0.3") })
        {
            var path = $"Library/packages.{name}.lock.json";
            Check(manifest["lockFiles"]!.AsArray().Any(x => (string?)x == path), path);
            Check((string?)Json(path)["dependencies"]!["net11.0"]![PackageId]!["resolved"] == version, path);
        }
        Check(!File.Exists(LibraryLock), LibraryLock);
        DeclarePackageSync(MappedPair);
        PackageSync();
        DeclarePackageTest();
        Bazel("test", "//:test", "--test_output=errors");
        Replace(LibraryProject, "12.0.3", "13.0.3");
        RejectSync("NU1004");
        Add("Name Space");
        Add("Name_Space");
        RejectUpdate("Project-specific NuGet lock names collide");
    }
}
