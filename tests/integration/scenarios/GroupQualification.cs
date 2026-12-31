internal sealed partial class Scenario
{
    private static readonly string[] QualificationFlags =
        ["--jobs=1", "--remote_cache=", "--disk_cache="];

    private void GroupQualification()
    {
        const string app = "App/App.csproj", use = "Use/Use.csproj", generator = "Generator/Generator.csproj";
        const string roots = """projects=["App/App.csproj","Use/Use.csproj"], mappings="mappings.json" """;
        const string settings = """{"projectDefaults":{"referenceBoundary":true,"properties":{"DisableTransitiveProjectReferences":"true"}}}""";
        Write("mappings.json", settings);
        Write("NuGet.Config", FeedXml);
        ReferenceJson(LibraryProject, "13.0.3");
        Write("Library/Message.cs", """namespace Hello; public static class Message { public static string Text() => Newtonsoft.Json.JsonConvert.SerializeObject("value"); }""");
        Write("App/Program.cs", "System.Console.WriteLine(Hello.Message.Text());");
        Write(use, Read(app).Replace("</ItemGroup>", """
            <ProjectReference Include="../Generator/Generator.csproj" ReferenceOutputAssembly="false" OutputItemType="Analyzer" />
            </ItemGroup>
            """));
        Write("Use/Program.cs", "System.Console.WriteLine(Hello.Message.Text() + Generated.Value);");
        Write(generator, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <Reference Include="Microsoft.CodeAnalysis" HintPath="$(MSBuildBinPath)/Roslyn/bincore/Microsoft.CodeAnalysis.dll" Private="false" />
              </ItemGroup>
            </Project>
            """);
        Write("Generator/Code.cs", """
            using Microsoft.CodeAnalysis;
            [Generator]
            public sealed class Generate : ISourceGenerator
            {
                public void Initialize(GeneratorInitializationContext context) { }
                public void Execute(GeneratorExecutionContext context) => context.AddSource("Value.g.cs",
                    "internal static class Generated { internal const int Value = 1; }");
            }
            """);
        UpdatePackages(roots);
        DeclarePackageSync(roots);
        Append(BuildFile, """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph", "msbuild_project_group")
            load("@rules_msbuild//msbuild/testing:defs.bzl", "msbuild_contract")

            COMMON = ["global.json", "NuGet.Config"]
            LIBRARY = glob(["Library/*"])
            APP = glob(["App/*"])
            GENERATOR = glob(["Generator/*"])
            USE = glob(["Use/*"])
            LOCK = "@nuget//:packages"

            msbuild_project_group(name="library", projects=["Library/Library.csproj"], framework="net11.0",
                srcs=LIBRARY, shared_srcs=COMMON)
            msbuild_project_group(name="app", projects=["App/App.csproj"], framework="net11.0",
                srcs=APP, shared_srcs=COMMON, deps=[":library"], executable_projects=["App/App.csproj"])
            msbuild_project_group(name="generator", projects=["Generator/Generator.csproj"], framework="net11.0",
                srcs=GENERATOR, shared_srcs=COMMON)
            msbuild_project_group(name="use", projects=["Use/Use.csproj"], framework="net11.0",
                srcs=USE, shared_srcs=COMMON, deps=[":library", ":generator"], executable_projects=["Use/Use.csproj"])

            [msbuild_contract(name=name, group=group, mappings="mappings.json", package_lock=LOCK,
                qualification="inferred" if infer else "auto") for name, group, infer in [
                    ("qualified", ":app", False), ("with_analyzer", ":use", False),
                    ("strict", ":app", True), ("strict_analyzer", ":use", True),
                ]]
            msbuild_graph(name="app_prepared", contract=":qualified", cache_restore=True)

            msbuild_contract(name="full_app", projects=["App/App.csproj"], srcs=APP+LIBRARY+COMMON,
                mappings="mappings.json", package_lock=LOCK)
            msbuild_contract(name="full_use", projects=["Use/Use.csproj"], srcs=USE+GENERATOR+LIBRARY+COMMON,
                mappings="mappings.json", package_lock=LOCK)

            [msbuild_graph(name=name, contract=contract, srcs=srcs, package_lock=LOCK, cache_restore=False)
                for name, contract, srcs in [
                    ("app_graph", ":qualified", APP+LIBRARY+COMMON), ("app_control", ":full_app", APP+LIBRARY+COMMON),
                    ("use_graph", ":with_analyzer", USE+GENERATOR+LIBRARY+COMMON), ("use_control", ":full_use", USE+GENERATOR+LIBRARY+COMMON),
                ]]

            """);

        const string appContract = "bazel-bin/qualified.sync-groups/app/graph.generated.json";
        const string useContract = "bazel-bin/with_analyzer.sync-groups/use/graph.generated.json";
        QualifyGroups(["//:qualified"], "app");
        QualifyGroups(["//:qualified", "--output_groups=group_contract_library"], "library");
        QualifyGroups(["//:strict"], "app");
        QualifyGroups(["//:with_analyzer"], "use");
        Contains(Fails("build", "//:strict_analyzer", "--jobs=1"), "Reference inference requires reviewed SDK projects without custom build logic");
        QualifyGroups(["//:full_app", "//:full_use"], "full_app", "full_use");
        Check(Hash(appContract) == Hash("bazel-bin/strict.sync-groups/app/graph.generated.json"), "Strict inference selection differs");
        CompareQualification("app", appContract, "app_graph", "app_control", "\"value\"");
        CompareQualification("use", useContract, "use_graph", "use_control", "\"value\"1");
        Bazel(["build", "//:app_prepared", .. QualificationFlags]);
        Check((bool?)Json("bazel-bin/app_prepared.graph/report.json")["cachedPackageRestore"] == true, "Inferred contract did not use its scoped Restore");
        Check(JsonNode.DeepEquals(InventoryFiles("bazel-bin/app_prepared.graph/workspace"), InventoryFiles("bazel-bin/app_control.graph/workspace")),
            "Prepared Restore output parity");
        var appConfiguration = Json(appContract)["Projects"]![app]!["Configurations"]![0]!;
        Check((string?)appConfiguration["CompilerReferences"]![LibraryProject] == "Library/obj/Release/net11.0/ref/Library.dll", "Wrong compiler reference");
        Check((string?)appConfiguration["DependencyCopies"]!["App/bin/Release/net11.0/Newtonsoft.Json.dll"] == SelectedJson, "Wrong package copy");
        var useConfiguration = Json(useContract)["Projects"]![use]!["Configurations"]![0]!;
        Check(useConfiguration["ImplementationDependencies"]!.AsArray().Any(node => (string?)node == generator), "Missing analyzer implementation dependency");

        Replace("Generator/Code.cs", "Value = 1", "Value = 2");
        QualifyGroups(["//:qualified", "--output_groups=+group_contract_library"]);
        QualifyGroups(["//:with_analyzer"], "use");
        QualifyGroups(["//:full_use"], "full_use");
        CompareQualification("use", useContract, "use_graph", "use_control", "\"value\"2");

        Append("App/packages.lock.json", "\n");
        QualifyGroups(["//:qualified", "--output_groups=+group_contract_library"], "app");
        QualifyGroups(["//:with_analyzer"]);
        Append("mappings.json", "\n");
        QualifyGroups(["//:qualified", "--output_groups=+group_contract_library"], "app", "library");
        QualifyGroups(["//:with_analyzer"], "use");

        Write("Independent/Independent.csproj", Read(LibraryProject));
        Write("Independent/Code.cs", "internal static class Independent { }");
        Copy(LibraryLock, "Independent/packages.lock.json");
        Append(BuildFile, """
            msbuild_project_group(name="independent", projects=["Independent/Independent.csproj"], framework="net11.0",
                srcs=glob(["Independent/*"]), shared_srcs=COMMON)
            msbuild_contract(name="independent_sync", group=":independent", package_lock=LOCK, mappings="mappings.json")

            """);
        QualifyGroups(["//:qualified", "--output_groups=+group_contract_library"]);
        QualifyGroups(["//:with_analyzer", "//:independent_sync"], "independent");

        // Extending the shared Bazel package inventory changes its consumers'
        // inputs even though only the independent project's native lock needs the new package.
        Replace("Independent/Independent.csproj", "13.0.3", "12.0.3");
        string declarations = Read(BuildFile);
        UpdatePackages("""projects=["App/App.csproj","Use/Use.csproj","Independent/Independent.csproj"], mappings="mappings.json" """);
        Write(BuildFile, declarations);
        QualifyGroups(["//:qualified", "--output_groups=+group_contract_library"], "app", "library");
        QualifyGroups(["//:with_analyzer", "//:independent_sync"], "independent", "use");

        QualifyEmptyLockedGroups();
    }

    private void QualifyEmptyLockedGroups()
    {
        Write("Empty/Empty.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>
            """);
        Write("Plain/Plain.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Empty/Empty.csproj" /></ItemGroup>
            </Project>
            """);
        Replace("App/App.csproj", "</ItemGroup>", """
            <ProjectReference Include="../Plain/Plain.csproj" /></ItemGroup>
            """);
        string declarations = Read(BuildFile);
        UpdatePackages("""projects=["App/App.csproj","Use/Use.csproj","Independent/Independent.csproj"], mappings="mappings.json" """);
        Write(BuildFile, declarations);
        Append(BuildFile, """
            msbuild_project_group(name="empty", projects=["Empty/Empty.csproj"], framework="net11.0",
                srcs=glob(["Empty/*"]), shared_srcs=COMMON)
            msbuild_project_group(name="plain", projects=["Plain/Plain.csproj"], framework="net11.0",
                srcs=glob(["Plain/*"]), shared_srcs=COMMON, deps=[":empty"])
            msbuild_project_group(name="mixed", projects=["App/App.csproj"], framework="net11.0",
                srcs=APP, shared_srcs=COMMON, deps=[":library", ":plain"], executable_projects=["App/App.csproj"])
            msbuild_contract(name="mixed_auto", group=":mixed", mappings="mappings.json", package_lock=LOCK)
            msbuild_contract(name="mixed_strict", group=":mixed", mappings="mappings.json", package_lock=LOCK,
                qualification="inferred")
            """);
        QualifyGroups(["//:mixed_auto", "--output_groups=+group_contract_plain"], "mixed", "plain");
        QualifyGroups(["//:mixed_strict", "--output_groups=+group_contract_plain,+group_contract_empty"],
            "mixed", "plain", "empty");
        const string plain = "bazel-bin/mixed_strict.sync-groups/plain/graph.generated.json";
        var contract = Json(plain);
        Check(contract["Restore"] is null && contract["PartitionReferences"] is JsonObject &&
            (bool?)contract["GroupRestoreEligible"] == true && contract["PackageDigests"]!.AsArray().Count > 0,
            "Package-free branch should use portable Restore under the shared package inventory");
        Check(Hash(plain) == Hash("bazel-bin/mixed_auto.sync-groups/plain/graph.generated.json"), "Strict empty branch contract differs");

        Delete("Empty/packages.lock.json");
        Contains(Fails("build", "//:mixed_strict", "--output_groups=group_contract_empty", "--jobs=1"), "Reference inference requires declared, locked SDK projects");
    }

    private void CompareQualification(string group, string contract, string graph, string control, string expected)
    {
        var scoped = Json(contract).AsObject();
        Check((bool?)scoped["GroupRestoreEligible"] == (group == "app"), $"{group} portable Restore eligibility");
        scoped.Remove("GroupRestoreEligible");
        var ordinary = OrdinaryGroupControl($"bazel-bin/full_{group}.sync-prepared/graph.generated.json");
        if (ordinary.Remove("GroupRestoreEligible", out var eligible))
            Check(!(bool)eligible!, "Only ordinary Restore fallback needs an eligibility marker");
        Check(JsonNode.DeepEquals(scoped, ordinary), $"{group} contract parity");
        Bazel(["build", "//:" + graph, "//:" + control, .. QualificationFlags]);
        string workspace = $"bazel-bin/{graph}.graph/workspace";
        Check(JsonNode.DeepEquals(InventoryFiles(workspace), InventoryFiles($"bazel-bin/{control}.graph/workspace")), $"{group} output parity");
        string project = group == "app" ? "App" : "Use";
        Check(Run(Path.GetFullPath(Env("INTEGRATION_HOST"), runfiles), $"{workspace}/{project}/bin/Release/net11.0/{project}.dll").Trim() == expected,
            $"{group} runtime output");
    }

    private void QualifyGroups(string[] targets, params string[] expected)
    {
        string trace = Path.Combine(Temp, "group-qualification.json");
        Bazel(["build", .. targets, .. QualificationFlags, "--execution_log_json_file=" + trace]);
        var scopes = Actions(trace).Where(action => (string?)action["mnemonic"] == "MSBuildSyncPrepare" && (bool?)action["cacheHit"] != true)
            .Select(action =>
            {
                string path = action["listedOutputs"]![0]!.ToString();
                return path.Contains(".sync-groups/", StringComparison.Ordinal) ? path.Split(".sync-groups/")[1].Split('/')[0] :
                    Path.GetFileName(Path.GetDirectoryName(path)!).Replace(".sync-prepared", "", StringComparison.Ordinal);
            }).Order(StringComparer.Ordinal).ToArray();
        Check(scopes.SequenceEqual(expected.Order(StringComparer.Ordinal)),
            $"Expected [{string.Join(", ", expected)}], qualified [{string.Join(", ", scopes)}]");
        Console.WriteLine($"Qualified [{string.Join(", ", scopes)}]");
    }
}
