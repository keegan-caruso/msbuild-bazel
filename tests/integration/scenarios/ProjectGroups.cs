internal sealed partial class Scenario
{
    private void ProjectGroups()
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

        const string declarations = """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_group_contract", "msbuild_project_group")
            load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")

            LEFT_DEPS = [":leaf"]

            msbuild_project_group(
                name = "leaf",
                projects = ["Leaf/Leaf.csproj"],
                srcs = glob(["Leaf/*"]),
                framework = "net11.0",
                shared_srcs = ["Directory.Build.props"],
            )

            msbuild_project_group(
                name = "left",
                projects = ["Left/Left.csproj"],
                srcs = glob(["Left/*"]),
                framework = "net11.0",
                shared_srcs = ["Directory.Build.props"],
                deps = LEFT_DEPS,
            )

            msbuild_project_group(
                name = "right",
                projects = ["Right/Right.csproj"],
                srcs = glob(["Right/*"]),
                framework = "net11.0",
                shared_srcs = ["Directory.Build.props"],
                deps = [":leaf"],
            )

            msbuild_project_group(
                name = "app",
                projects = ["App/App.csproj"],
                srcs = glob(["App/*"]),
                framework = "net11.0",
                shared_srcs = ["Directory.Build.props", "GroupRefs.props"],
                executable_projects = ["App/App.csproj"],
                deps = [":left", ":right"],
            )

            msbuild_sync(
                name = "scoped",
                group = ":app",
                mappings = "mappings.json",
                contract_only = True,
                package_build = False,
            )

            msbuild_group_contract(name = "left_contract", sync = ":scoped", group = ":left")

            msbuild_sync(
                name = "control",
                projects = ["App/App.csproj"],
                srcs = glob(["App/*", "Leaf/*", "Left/*", "Right/*"]) + ["Directory.Build.props", "GroupRefs.props"],
                mappings = "mappings.json",
                contract_only = True,
                package_build = False,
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
            Check(scoped.Remove("GroupRestoreEligible") && JsonNode.DeepEquals(scoped, Json(controlContract)), message);
        }
        CheckGroupActions("//:left_contract", allGroups: false, "left");
        Check(Json(GroupContract("scoped", "left"))["Projects"]!.AsObject().Select(project => project.Key)
            .Order(StringComparer.Ordinal).SequenceEqual(["Leaf/Leaf.csproj", "Left/Left.csproj"]),
            "Selected contract does not match its own closure");
        CheckGroupActions("//:scoped", allGroups: true, "app", "leaf", "right");
        Bazel("build", "//:control", "--jobs=1");
        Check(!File.Exists("bazel-bin/control.sync-prepared/graph.generated.bzl"), "Whole contract emitted a Starlark sidecar");
        CheckControlParity("Scoped contract differs from whole Sync");
        Check(Json(scopedContract)["Projects"]!["Right/Right.csproj"] is not null, "Missing imported Release edge");

        string import = Read("GroupRefs.props");
        Replace("GroupRefs.props", "== 'full'", "== 'partial'");
        CheckGroupActions("//:scoped", allGroups: true, "app");
        Check(Json(scopedContract)["Projects"]!["Right/Right.csproj"] is null, "Inactive mapped edge was loaded");
        Write("GroupRefs.props", import);
        CheckGroupActions("//:scoped", allGroups: true, "app");

        // A new disconnected declaration has no effect on the requested group contracts.
        Write("Independent/Independent.csproj", Read("Leaf/Leaf.csproj"));
        Write("Independent/Code.cs", "internal sealed class Independent {}");
        Append(BuildFile, """
            msbuild_project_group(
                name = "independent",
                projects = ["Independent/Independent.csproj"],
                srcs = glob(["Independent/*"]),
                shared_srcs = ["Directory.Build.props"],
                framework = "net11.0",
            )

            msbuild_group_contract(name = "unrelated_contract", sync = ":scoped", group = ":independent")

            """);
        CheckGroupActions("//:scoped", allGroups: true);
        Contains(Fails("build", "//:unrelated_contract", "--jobs=1"), "outside the declared groups for Sync");
        Write("App/Extra.cs", "internal sealed class Extra {}");
        CheckGroupActions("//:scoped", allGroups: true, "app");
        Contains(Read(scopedContract), "App/Extra.cs");

        const string left = "Left/Left.csproj";
        string leftProject = Read(left);
        Replace(left, "</ItemGroup>", """<ProjectReference Include="../Independent/Independent.csproj" /></ItemGroup>""");
        Replace(BuildFile, """LEFT_DEPS = [":leaf"]""", """LEFT_DEPS = [":leaf", ":independent"]""");
        CheckGroupActions("//:scoped", allGroups: true, "app", "independent", "left");
        Check(Json(scopedContract)["Projects"]!["Independent/Independent.csproj"] is not null, "Missing reachable group addition");
        Check(Json(GroupContract("scoped", "right"))["Projects"]!["Independent/Independent.csproj"] is null, "Unrelated sibling acquired the new project");
        Write(left, leftProject);
        Write(BuildFile, declarations);

        Write("Directory.Build.props", "<Project><PropertyGroup><SharedSetting>updated</SharedSetting></PropertyGroup></Project>");
        CheckGroupActions("//:scoped", allGroups: true, "app", "leaf", "left", "right");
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
    }

    private void GroupCompileMembership()
    {
        Delete("Directory.Build.props", "GroupRefs.props");
        Diamond();
        Write(BuildFile, """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph", "msbuild_group_contract", "msbuild_project_group")
            load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")

            msbuild_project_group(name = "leaf", projects = ["Leaf/Leaf.csproj"], framework = "net11.0",
                srcs = glob(["Leaf/*"]))
            msbuild_project_group(name = "left", projects = ["Left/Left.csproj"], framework = "net11.0",
                srcs = glob(["Left/*"]), deps = [":leaf"])
            msbuild_project_group(name = "right", projects = ["Right/Right.csproj"], framework = "net11.0",
                srcs = glob(["Right/*"]), deps = [":leaf"])
            msbuild_project_group(name = "app", projects = ["App/App.csproj"], framework = "net11.0",
                srcs = glob(["App/*"]), deps = [":left", ":right"], executable_projects = ["App/App.csproj"])

            msbuild_sync(name = "membership", group = ":app", contract_only = True,
                package_build = False, compile_membership = True)
            msbuild_group_contract(name = "member_left", sync = ":membership", group = ":left")
            msbuild_graph(name = "member_build", contract = ":member_left", cache_restore = True, linux_stable_paths = False)
            msbuild_graph(name = "invalid_pack", contract = ":member_left", target = "Pack",
                srcs = glob(["Left/*", "Leaf/*"]))

            """);
        CheckGroupActions("//:membership", allGroups: true, "app", "leaf", "left", "right");
        Contains(Fails("build", "//:invalid_pack", "--jobs=1"), "compile_membership contracts require an ordinary Build target");

        string leftContract = GroupContract("membership", "left");
        string digest = Hash(leftContract);
        string trace = Path.Combine(Temp, "membership-build.json");
        string[] build = ["build", "//:member_build", "--jobs=1", "--disk_cache=", "--remote_cache=", "--execution_log_json_file=" + trace];
        Bazel(build);
        Check(Json("bazel-bin/member_build.graph/report.json")["partitionRestore"]!.GetValue<bool>() == !OperatingSystem.IsWindows(),
            "Build chose the wrong Restore mode for this host");
        const string assembly = "bazel-bin/member_build.graph/workspace/Left/bin/Release/net11.0/Left.dll";
        string originalAssembly = Hash(assembly);
        Replace("Left/Code.cs", "Leaf.Value()", "Leaf.Value() + 1");
        Bazel(build);
        var actions = Actions(trace).Select(action => (string?)action["mnemonic"]).ToArray();
        Check(actions.Count(mnemonic => mnemonic == "MSBuildGraph") == 1 &&
            !actions.Any(mnemonic => mnemonic is "MSBuildSyncPrepare" or "MSBuildGraphRestore"),
            "A C# body edit must keep the group contract and Restore cached while rebuilding the assembly");
        Check(Hash(assembly) != originalAssembly, "Build did not use the edited source bytes");
        CheckGroupActions("//:membership", allGroups: true);
        Check(Hash(leftContract) == digest, "A C# body edit changed the membership contract");
        Write("Left/Extra.cs", "internal sealed class LeftExtra {}");
        CheckGroupActions("//:membership", allGroups: true, "app", "left");
        Contains(Read(leftContract), "Left/Extra.cs");
    }

    private static string GroupContract(string sync, string group) => $"bazel-bin/{sync}.sync-groups/{group}/graph.generated.json";

    private void CheckGroupActions(string target, bool allGroups, params string[] expected)
    {
        string trace = Path.Combine(Temp, "group-scope.json");
        string[] groupArgs = allGroups ? ["--output_groups=+group_contracts"] : [];
        Bazel(["build", target, "--jobs=1", "--execution_log_json_file=" + trace, .. groupArgs]);
        var preparations = Actions(trace).Where(action => (string?)action["mnemonic"] == "MSBuildSyncPrepare").ToArray();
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
