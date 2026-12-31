internal sealed partial class Scenario
{
    private static JsonObject OrdinaryGroupControl(string path)
    {
        // Ordinary contracts carry output selectors for execution-time lookup.
        // Group selectors are resolved at analysis time. Compare everything else.
        var control = Json(path).AsObject();
        foreach (string field in new[] { "ProjectOutputs", "PublishOutputs" })
        {
            Check(control.Remove(field, out var outputs) && outputs is JsonObject { Count: > 0 } entries &&
                entries.All(pair => pair.Key.Contains('|') && pair.Value is JsonArray { Count: 3 }),
                $"Missing or invalid {field} in {path}");
        }
        return control;
    }

    public void ProjectGroups()
    {
        Diamond();
        const string app = "App/App.csproj";
        const string importedEdge = "../Right/Right.csproj";
        Replace(app, $"""<ProjectReference Include="{importedEdge}" />""", "");
        Replace(app, "</Project>", """<Import Project="../GroupRefs.props" /></Project>""");
        Write("GroupRefs.props", $"""
            <Project>
              <ItemGroup Condition="'$(Configuration)' == 'Release' and '$(Flavor)' == 'full'">
                <ProjectReference Include="{importedEdge}" />
              </ItemGroup>
            </Project>
            """);
        Write("Directory.Build.props", "<Project />");
        Write("mappings.json", """{"projectDefaults":{"properties":{"Flavor":"full"}}}""");

        var build = new BuildFileBuilder();
        build.Load("graph", "project_group");
        build.Add("""load("@rules_msbuild//msbuild/testing:defs.bzl", "msbuild_contract")""");
        build.DiamondGroups(imports: true);
        string declarations = build + """
            msbuild_contract(
                name = "scoped",
                group = ":app",
                mappings = "mappings.json",
                qualification = "none",
            )

            msbuild_contract(
                name = "control",
                projects = ["App/App.csproj"],
                srcs = glob(["App/*", "Leaf/*", "Left/*", "Right/*"]) + ["Directory.Build.props", "GroupRefs.props"],
                mappings = "mappings.json",
                qualification = "none",
            )

            """;
        Write("check_coverage.bzl", """
            def _check(ctx):
                info = ctx.attr.sync[InstrumentedFilesInfo]
                sources = sorted([f.path for f in info.instrumented_files.to_list()])
                if sources != ["App/Code.cs", "Leaf/Code.cs", "Left/Code.cs", "Right/Code.cs"]:
                    fail("Unexpected grouped Sync coverage sources: " + str(sources))
                return []
            check_coverage = rule(implementation = _check, attrs = {"sync": attr.label()})
            """);
        Write(BuildFile, "load(\":check_coverage.bzl\", \"check_coverage\")\n" + declarations +
            "check_coverage(name = \"check_coverage\", sync = \":scoped\")\n");
        Bazel("build", "//:check_coverage", "--nobuild", "--collect_code_coverage", "--instrumentation_filter=^//");
        Write(BuildFile, declarations);
        string scopedContract = GroupContract("scoped", "app");
        const string controlContract = "bazel-bin/control.sync-prepared/graph.generated.json";
        void CheckControlParity(string message)
        {
            var scoped = Json(scopedContract).AsObject();
            Check(scoped.Remove("GroupRestoreEligible") && JsonNode.DeepEquals(scoped, OrdinaryGroupControl(controlContract)), message);
        }
        CheckGroupActions("//:scoped", "group_contract_left", "left");
        Check(Json(GroupContract("scoped", "left"))["Projects"]!.AsObject().Select(project => project.Key)
            .Order(StringComparer.Ordinal).SequenceEqual(["Leaf/Leaf.csproj", "Left/Left.csproj"]),
            "Selected contract does not match its own closure");
        CheckGroupActions("//:scoped", "+group_contracts", "app", "leaf", "right");
        Bazel("build", "//:control", "--jobs=1");
        Check(!File.Exists("bazel-bin/control.sync-prepared/graph.generated.bzl"), "Whole contract emitted a Starlark sidecar");
        CheckControlParity("Scoped contract differs from whole Sync");
        Check(Json(scopedContract)["Projects"]!["Right/Right.csproj"] is not null, "Missing imported Release edge");

        string import = Read("GroupRefs.props");
        Replace("GroupRefs.props", "== 'full'", "== 'partial'");
        CheckGroupActions("//:scoped", "+group_contracts", "app");
        Check(Json(scopedContract)["Projects"]!["Right/Right.csproj"] is null, "Inactive mapped edge was loaded");
        Write("GroupRefs.props", import);
        CheckGroupActions("//:scoped", "+group_contracts", "app");

        // A new disconnected declaration has no effect on the requested group contracts.
        Write("Independent/Independent.csproj", Read("Leaf/Leaf.csproj"));
        Write("Independent/Code.cs", "internal sealed class Independent {}");
        var unrelated = new BuildFileBuilder();
        unrelated.Group("independent", "Independent", """shared_srcs = ["Directory.Build.props"]""");
        unrelated.Add("""msbuild_graph(name = "unrelated_build", contract = ":scoped", group = ":independent")""");
        Append(BuildFile, unrelated.ToString());
        CheckGroupActions("//:scoped", "+group_contracts");
        Contains(Fails("build", "//:unrelated_build", "--jobs=1"), "outside the declared groups for Sync");
        Write("App/Extra.cs", "internal sealed class Extra {}");
        CheckGroupActions("//:scoped", "+group_contracts", "app");
        Contains(Read(scopedContract), "App/Extra.cs");

        const string left = "Left/Left.csproj";
        string leftProject = Read(left);
        Replace(left, "</ItemGroup>", """<ProjectReference Include="../Independent/Independent.csproj" /></ItemGroup>""");
        Replace(BuildFile, """LEFT_DEPS = [":leaf"]""", """LEFT_DEPS = [":leaf", ":independent"]""");
        CheckGroupActions("//:scoped", "+group_contracts", "app", "independent", "left");
        Check(Json(scopedContract)["Projects"]!["Independent/Independent.csproj"] is not null, "Missing reachable group addition");
        Check(Json(GroupContract("scoped", "right"))["Projects"]!["Independent/Independent.csproj"] is null, "Unrelated sibling acquired the new project");
        Write(left, leftProject);
        Write(BuildFile, declarations);

        Write("Directory.Build.props", "<Project><PropertyGroup><SharedSetting>updated</SharedSetting></PropertyGroup></Project>");
        CheckGroupActions("//:scoped", "+group_contracts", "app", "leaf", "left", "right");
        Bazel("build", "//:control", "--jobs=1");
        CheckControlParity("Shared import edit differs from whole Sync");

        // The imported edge is allowed to be inactive. In the selected
        // configuration where it is active, a missing group edge fails.
        Replace(BuildFile, """deps = [":left", ":right"]""", """deps = [":left"]""");
        Contains(Fails("build", "//:scoped", "--jobs=1"), "Undeclared project group edge: App/App.csproj");
        Replace(BuildFile, """group = ":app",""", """group = ":app", configuration = "Debug",""");
        Bazel("build", "//:scoped", "--jobs=1");
        Check(Json(scopedContract)["Projects"]!["Right/Right.csproj"] is null, "Inactive Release edge was loaded");

        Write(BuildFile, declarations);
        Replace("GroupRefs.props", "</Project>", """
              <ItemGroup><ProjectReference Include="../Leaf/Leaf.csproj" /></ItemGroup>
            </Project>
            """);
        Contains(Fails("build", "//:scoped", "--jobs=1"), "-> Leaf/Leaf.csproj; add its owning group to deps");
        Write("GroupRefs.props", import);

        Replace("GroupRefs.props", "Include=", """AdditionalProperties="GroupVariant=child" Include=""");
        Contains(Fails("build", "//:scoped", "--jobs=1"), "Project group edge changes global property GroupVariant");
        Write("GroupRefs.props", import);

        Replace(BuildFile, """shared_srcs = ["Directory.Build.props"],""", """shared_srcs = [],""");
        Contains(Fails("build", "//:scoped", "--jobs=1"), "Missing input in project group");

        Write(BuildFile, declarations);
        Replace(BuildFile, """executable_projects = ["App/App.csproj"],""", """
            executable_projects = ["App/App.csproj"],
                assembly_names = {"App/App.csproj": "Different"},
            """);
        Contains(Fails("build", "//:scoped", "--jobs=1"), "Project group output metadata differs from MSBuild");

        Write(BuildFile, declarations);
        Replace(BuildFile, """LEFT_DEPS = [":leaf"]""", """LEFT_DEPS = [":app"]""");
        Contains(Fails("build", "//:scoped", "--jobs=1"), "cycle in dependency graph");

        Write(BuildFile, declarations);
        Write("GroupRefs.props", "<!-- Exists('commented.props') $([System.IO.File]::Exists('commented.props')) -->\n" + import);
        Bazel("build", "//:scoped", "--jobs=1");
        Write("GroupRefs.props", import);
        Replace("GroupRefs.props", "Include=", $$"""Condition="Exists('{{importedEdge}}')" Include=""");
        Contains(Fails("build", "//:scoped", "--jobs=1"), "without filesystem probes");

        GroupCompileMembership();
        GroupOutputPaths();
    }

    private void GroupOutputPaths()
    {
        Write("CustomSource/CustomSource.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <BaseOutputPath>../custom/library/</BaseOutputPath>
              </PropertyGroup>
            </Project>
            """);
        Write("CustomSource/Code.cs", "public static class CustomSource { public static int Value => 42; }");
        Write("Custom.props", """
            <Project>
              <PropertyGroup Condition="Exists('$(MSBuildThisFileDirectory)$(MSBuildThisFileName).tag')">
                <OutputPath>../custom/app/</OutputPath>
              </PropertyGroup>
            </Project>
            """);
        Write("Custom.tag", "");
        Write("CustomApp/feature.tag", "");
        Write("CustomApp/CustomApp.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="$([MSBuild]::GetPathOfFileAbove('Custom.props'))" />
              <PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup>
              <ItemGroup Condition="Exists('$(MSBuildProjectDirectory)/feature.tag')">
                <ProjectReference Include="../CustomSource/CustomSource.csproj" />
              </ItemGroup>
            </Project>
            """);
        Write("CustomApp/Program.cs", """
            System.Console.WriteLine(Api.Read());
            public static class Api { public static int Read() => CustomSource.Value; }
            """);
        Write("CustomTests/CustomTests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup>
              <ItemGroup><ProjectReference Include="../CustomApp/CustomApp.csproj" /></ItemGroup>
            </Project>
            """);
        Write("CustomTests/Program.cs", "return Api.Read() == 42 ? 0 : 1;");
        Write(BuildFile, """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_contract", "msbuild_graph", "msbuild_graph_layout", "msbuild_project_group")
            LIB = "CustomSource/CustomSource.csproj"
            APP = "CustomApp/CustomApp.csproj"
            msbuild_project_group(name = "library", projects = [LIB], framework = "net11.0",
                srcs = glob(["CustomSource/*"]), output_paths = {LIB: "custom/library/Release/net11.0"})
            msbuild_project_group(name = "app", projects = [APP], framework = "net11.0", deps = [":library"],
                srcs = glob(["CustomApp/*"]), shared_srcs = ["Custom.props", "Custom.tag"],
                executable_projects = [APP], output_paths = {APP: "custom/app/net11.0"})
            TESTS = "CustomTests/CustomTests.csproj"
            msbuild_project_group(name = "tests", projects = [TESTS], framework = "net11.0", deps = [":app"],
                srcs = glob(["CustomTests/*"]), executable_projects = [TESTS])
            msbuild_contract(name = "custom", group = ":tests")
            msbuild_graph(name = "lib_build", contract = ":custom", group = ":library", split_outputs = True)
            msbuild_graph(name = "app_build", contract = ":custom", group = ":app", split_outputs = True,
                external_projects = [":lib_build"])
            msbuild_graph_layout(name = "custom_delivery", graph = ":app_build", project = APP)
            msbuild_graph(name = "tests_build", contract = ":custom", group = ":tests", split_outputs = True,
                external_projects = [":app_build"])
            msbuild_graph_layout(name = "custom_tests", graph = ":tests_build", project = TESTS)
            """);
        Bazel("build", "//:custom_delivery", "//:custom_tests", "--jobs=1", "--@rules_msbuild//msbuild:sandbox_inputs");
        Check(Run(HostDotnet, "bazel-bin/custom_delivery.layout/CustomApp.dll").Trim() == "42", "Custom output delivery");
        Run(HostDotnet, "bazel-bin/custom_tests.layout/CustomTests.dll");
        Check((int?)Json("bazel-bin/tests_build.graph/report.json")["compilerTasks"] == 1,
            "Tests recompiled the executable dependency");
        Check(File.Exists("bazel-bin/lib_build.graph/files/custom/library/Release/net11.0/CustomSource.dll"), "Custom BaseOutputPath");
        Check(File.Exists("bazel-bin/app_build.graph/files/custom/app/net11.0/CustomApp.dll"), "Custom OutputPath");
        foreach (var suffix in new[] { ".runtimeconfig.json", ".deps.json" })
        {
            Check(File.Exists("bazel-bin/custom_delivery.layout/CustomApp" + suffix), "Missing executable product " + suffix);
            Check(!File.Exists("bazel-bin/custom_tests.layout/CustomApp" + suffix), "Unexpected executable copy " + suffix);
        }
        Replace("CustomApp/CustomApp.csproj", "</Project>", """
            <ItemGroup><None Update="feature.tag" CopyToOutputDirectory="Always" /></ItemGroup></Project>
            """);
        Contains(Fails("build", "//:custom_tests", "--jobs=1"), "Project requires a standard reference boundary");
        Replace(BuildFile, "custom/app/net11.0", "../escape");
        Contains(Fails("build", "//:custom", "--nobuild"), "Expected a workspace-relative output directory");
    }

    private void GroupCompileMembership()
    {
        Delete("Directory.Build.props", "GroupRefs.props");
        Diamond();
        var groups = new BuildFileBuilder();
        groups.Load("graph", "project_group", "contract");
        groups.DiamondGroups();
        Write(BuildFile, groups + """
            msbuild_contract(name = "membership", group = ":app")
            msbuild_graph(name = "member_build", contract = ":membership", group = ":left")
            msbuild_graph(name = "member_publish", contract = ":membership", group = ":app", target = "Publish")
            msbuild_graph(name = "member_pack", contract = ":membership", group = ":left", target = "Pack",
                srcs = glob(["Left/*", "Leaf/*"]))

            """);
        CheckGroupActions("//:membership", "+group_contracts", "app", "leaf", "left", "right");
        Bazel("build", "//:member_pack", "//:member_publish", "--jobs=1");
        Check(File.Exists("bazel-bin/member_publish.graph/workspace/App/bin/Release/net11.0/publish/App.dll"),
            "Membership Publish did not stage the executable");

        string leftContract = GroupContract("membership", "left");
        string digest = Hash(leftContract);
        ExecutionTrace Build() => Trace(Path.Combine(Temp, "membership-build.json"), ["build", "//:member_build", .. QualificationFlags]);
        Build();
        Check(Json("bazel-bin/member_build.graph/report.json")["partitionRestore"]!.GetValue<bool>() == !OperatingSystem.IsWindows(),
            "Build chose the wrong Restore mode for this host");
        const string assembly = "bazel-bin/member_build.graph/workspace/Left/bin/Release/net11.0/Left.dll";
        string originalAssembly = Hash(assembly);
        Replace("Left/Code.cs", "Leaf.Value()", "Leaf.Value() + 1");
        Build().Expect(("MSBuildGraph", 1), ("MSBuildSyncPrepare", 0), ("MSBuildGraphRestore", 0));
        Check(Hash(assembly) != originalAssembly, "Build did not use the edited source bytes");
        CheckGroupActions("//:membership", "+group_contracts");
        Check(Hash(leftContract) == digest, "A C# body edit changed the membership contract");
        Write("Left/Extra.cs", "internal sealed class LeftExtra {}");
        CheckGroupActions("//:membership", "+group_contracts", "app", "left");
        Contains(Read(leftContract), "Left/Extra.cs");

        const string leaf = "Leaf/Leaf.csproj";
        Replace(leaf, "</PropertyGroup>", "<CustomBuildLabel>leaf</CustomBuildLabel></PropertyGroup>");

        // Both declarations use filegroups. Analysis must inspect the resolved
        // files before dropping source bodies from the Sync action.
        Write("Directory.Build.props", "<Project />");
        Append(BuildFile, """
            filegroup(name = "plain_files", srcs = glob(["Leaf/*"]))
            filegroup(name = "import_files", srcs = [":plain_files", "Directory.Build.props"])
            msbuild_contract(name = "plain", projects = ["Leaf/Leaf.csproj"], srcs = [":plain_files"])
            msbuild_contract(name = "full", projects = ["Leaf/Leaf.csproj"], srcs = [":plain_files"], full_sync = True)
            msbuild_contract(name = "imports", projects = ["Leaf/Leaf.csproj"], srcs = [":import_files"])
            msbuild_project_group(name = "with_props", projects = ["Leaf/Leaf.csproj"], framework = "net11.0",
                srcs = [":plain_files"], shared_srcs = ["Directory.Build.props"])
            msbuild_contract(name = "group_imports", group = ":with_props")
            """);
        var trace = Trace(Path.Combine(Temp, "membership-inputs.json"), ["build", "//:plain", "//:full", "//:imports", "//:group_imports", .. QualificationFlags]);
        var syncs = trace.For("MSBuildSyncPrepare")
            .ToDictionary(action => action["targetLabel"]!.ToString().Split(':').Last());
        bool ReadsBody(string name) => syncs[name]["inputs"]!.AsArray().Any(input => (string?)input!["path"] == "Leaf/Code.cs");
        Check(!ReadsBody("plain") && ReadsBody("full") && ReadsBody("imports") && ReadsBody("group_imports"),
            "Only plain C# contracts should omit source bytes from Sync");

        string plain = Read(leaf);
        foreach (string element in new[]
        {
            """<PropertyGroup Condition="false"><Label>inactive</Label></PropertyGroup>""",
            """<ItemGroup><Compile Remove="$(Generated)/*.cs" /></ItemGroup>""",
            """<Import Project="unused.props" Condition="false" />""",
            """<UsingTask TaskName="Unused" AssemblyFile="Unused.dll" Condition="false" />""",
        })
        {
            Write(leaf, plain.Replace("</Project>", element + "</Project>"));
            Contains(Fails("build", "//:plain"), "Compile membership requires plain C# SDK projects");
        }
        Write(leaf, plain.Replace("</PropertyGroup>", "<PublishAot>true</PublishAot></PropertyGroup>"));
        Contains(Fails("build", "//:plain"), "Set full_sync = True on msbuild_contract and managed_sdk = False");

        const string webProject = "Web/Web.csproj";
        Write(webProject, """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <CustomBuildLabel>literal</CustomBuildLabel>
              </PropertyGroup>
            </Project>
            """);
        Write("Web/Program.cs", "System.Console.WriteLine(42);");
        Append(BuildFile, """

            msbuild_contract(name = "web", projects = ["Web/Web.csproj"], srcs = glob(["Web/*"]))
            msbuild_graph(name = "web_build", contract = ":web")
            msbuild_contract(name = "web_full", projects = ["Web/Web.csproj"], srcs = glob(["Web/*"]), full_sync = True)
            msbuild_graph(name = "web_full_build", contract = ":web_full")
            """);
        ExecutionTrace WebBuild() => Trace(Path.Combine(Temp, "web-build.json"), ["build", "//:web_build", .. QualificationFlags]);
        const string webAssembly = "bazel-bin/web_build.graph/workspace/Web/bin/Release/net11.0/Web.dll";
        WebBuild();
        string originalWeb = Hash(webAssembly);
        Replace("Web/Program.cs", "42", "43");
        WebBuild().Expect(("MSBuildSyncPrepare", 0), ("MSBuildGraph", 1));
        Check(Hash(webAssembly) != originalWeb, "Web body edit must rebuild the assembly without running Sync");

        Replace(webProject, ">literal<", ">$(Configuration)<");
        Contains(Fails("build", "//:web"), "Set full_sync = True on msbuild_contract");
        Bazel("build", "//:web_full_build", "--jobs=1");
        Check(File.Exists("bazel-bin/web_full_build.graph/workspace/Web/bin/Release/net11.0/Web.dll"), "Full Sync Web build failed");
    }

    private static string GroupContract(string sync, string group) => $"bazel-bin/{sync}.sync-groups/{group}/graph.generated.json";

    private void CheckGroupActions(string target, string? outputGroup, params string[] expected)
    {
        string[] groupArgs = outputGroup != null ? ["--output_groups=" + outputGroup] : [];
        var trace = Trace(Path.Combine(Temp, "group-scope.json"), ["build", target, "--jobs=1", .. groupArgs]);
        var preparations = trace.For("MSBuildSyncPrepare");
        Check(preparations.All(action => action["listedOutputs"]!.AsArray().Count == 1 &&
            action["listedOutputs"]![0]!.ToString().EndsWith("/graph.generated.json", StringComparison.Ordinal)), "Contract preparation declared a sidecar");
        var groups = preparations.Where(action => (bool?)action["cacheHit"] != true)
            .Select(action => action["listedOutputs"]![0]!.ToString().Split(".sync-groups/")[1].Split('/')[0])
            .Order(StringComparer.Ordinal).ToArray();
        Check(groups.SequenceEqual(expected.Order(StringComparer.Ordinal)),
            $"Expected {target} to evaluate [{string.Join(", ", expected)}], evaluated [{string.Join(", ", groups)}]");
        Console.WriteLine($"{target} evaluated [{string.Join(", ", groups)}]");
    }
}
