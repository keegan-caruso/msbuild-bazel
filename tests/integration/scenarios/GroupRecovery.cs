internal sealed partial class Scenario
{
    private void GroupRecovery()
    {
        Diamond();
        const string foundation = "Leaf/Leaf.csproj";
        Write("Left/Unused.cs", "internal sealed class Unused {}");
        Write("Leaf/Code.cs", """
            public static class Leaf
            {
            #if EDITED
                public static int Value() => 2;
            #else
                public static int Value() => 1;
            #endif
            }
            """);
        var declarations = SelectGroupLayouts(GroupBuildDeclarations).Replace("""SOURCES = glob(["App/*", "Leaf/*", "Left/*", "Right/*"])""",
            """SOURCES = glob(["App/*", "Leaf/*", "Left/*", "Right/*", "Independent/*", "Extra/*"], allow_empty = True)""");
        Write(BuildFile, declarations);
        string[] diamond = ["leaf_build", "left_build", "right_build", "app_build"];
        string[] allGroups = [.. diamond, "independent_build", "extra_build"];
        string[] independentLayouts = ["//:independent_delivery", "//:independent_control"];

        void Delivery(string edit, int value, int? wholeCompilers, string[] expected, string[]? additionalTargets = null)
        {
            string trace = Path.Combine(Temp, edit + ".execution.json");
            Bazel(["build", "//:delivery", "//:control", "--jobs=1", "--execution_log_json_file=" + trace,
                .. additionalTargets ?? []]);
            GroupCompilers(edit, trace, expected);
            if (wholeCompilers is { } count)
                VerifyWholeCompile(edit, trace, count);
            else
                Check(Actions(trace).Length == 0, edit + " executed actions");
            VerifyGroupLayout(edit, "delivery", "control");
            if (additionalTargets != null) VerifyGroupLayout(edit, "independent_delivery", "independent_control");
            Check(Run(HostDotnet, "bazel-bin/delivery.layout/App.dll").Trim() == value.ToString(), edit + " app result");
        }

        Delivery("cold", 2, 4, diamond);
        Delivery("no-op", 2, null, []);
        Write("Left/Added.cs", "internal sealed class Added {}");
        Delivery("add-source", 2, 4, ["left_build", "app_build"]);
        Delete("Left/Unused.cs");
        Delivery("remove-source", 2, 4, ["left_build", "app_build"]);

        Copy(foundation, "Independent/Independent.csproj");
        Write("Independent/Code.cs", "public sealed class Independent {}");
        Append(BuildFile, """
            msbuild_project_group(name = "independent", projects = ["Independent/Independent.csproj"], framework = "net11.0",
                srcs = glob(["Independent/*"]))
            msbuild_sync(name = "standalone", group = ":independent", contract_only = True, compile_membership = True,
                package_build = False)
            msbuild_group_contract(name = "independent_contract", sync = ":standalone", group = ":independent")
            msbuild_graph(name = "independent_build", contract = ":independent_contract", split_outputs = True)
            msbuild_graph_layout(name = "independent_delivery", graph = ":independent_build", project = "Independent/Independent.csproj")
            msbuild_graph_layout(name = "independent_control", graph = ":whole", project = "Independent/Independent.csproj")

            """);
        Replace(BuildFile, """projects = ["App/App.csproj"], srcs = SOURCES""",
            """projects = ["App/App.csproj", "Independent/Independent.csproj"], srcs = SOURCES""");
        Replace(BuildFile, """["App/bin/Release/net11.0", "App.dll", "Exe"]}""",
            """
            ["App/bin/Release/net11.0", "App.dll", "Exe"],
                    "Independent/Independent.csproj|net11.0": ["Independent/bin/Release/net11.0", "Independent.dll", "Library"]}
            """);
        Delivery("add-independent-project", 2, 5, ["independent_build"], independentLayouts);

        Copy(foundation, "Extra/Extra.csproj");
        Write("Extra/Code.cs", "public static class Extra { public static int Value() => 5; }");
        Append(BuildFile, """
            msbuild_project_group(name = "extra", projects = ["Extra/Extra.csproj"], framework = "net11.0",
                srcs = glob(["Extra/*"]))
            msbuild_group_contract(name = "extra_contract", sync = ":scoped", group = ":extra")
            msbuild_graph(name = "extra_build", contract = ":extra_contract", split_outputs = True, output_layouts = [])

            """);
        Replace(BuildFile, """deps = [":left", ":right"]""", """deps = [":left", ":right", ":extra"]""");
        Replace(BuildFile, """external_projects = [":left_build", ":right_build"]""",
            """external_projects = [":left_build", ":right_build", ":extra_build"]""");
        Replace("App/App.csproj", "</ItemGroup>", """<ProjectReference Include="../Extra/Extra.csproj" /></ItemGroup>""");
        Replace("App/Code.cs", "Right.Value()", "Right.Value() + Extra.Value()");
        Delivery("add-referenced-project", 7, 6, ["app_build", "extra_build"], independentLayouts);

        // An authored import requires ordinary scoped evaluation.
        Replace(BuildFile, ", compile_membership = True", "");
        Replace(BuildFile, """framework = "net11.0",""", """framework = "net11.0", shared_srcs = ["Directory.Build.props"],""");
        Replace(BuildFile, "SOURCES = glob(", """SOURCES = ["Directory.Build.props"] + glob(""");
        Write(DirectoryProps, "<Project><PropertyGroup><DefineConstants>BASELINE</DefineConstants></PropertyGroup></Project>");
        Delivery("add-shared-import", 7, 6, allGroups, independentLayouts);
        Replace(DirectoryProps, "BASELINE", "EDITED");
        Delivery("edit-shared-import", 9, 6, allGroups, independentLayouts);
        RecoverGroupLayouts(allGroups);
        foreach (string project in new[] { "Leaf", "Left", "Right", "Extra" })
            VerifyGroupPublication(project.ToLowerInvariant() + "_build", project, false, project != "Leaf" && project != "Extra");
        VerifyGroupPublication("app_build", "App", true);
    }

    private void RecoverGroupLayouts(string[] groups)
    {
        JsonObject seed = new();
        RecoverHttpOutputs(["//:delivery", "//:independent_delivery", .. groups.Select(group => "//:" + group),
            "--jobs=1", "--output_groups=+diagnostics"], trace =>
        {
            GroupCompilers("http-seed", trace, groups);
            seed = GroupOutputInventory(Actions(trace));
            Save(Path.Combine(RecoveryEvidence, "http-seed.inventory.json"), seed);
        }, trace =>
        {
            RemoteHits(trace, ("MSBuildGraph", groups.Length), ("MSBuildSyncPrepare", groups.Length), ("MSBuildGraphLayout", 2));
            var recovered = GroupOutputInventory(Actions(trace));
            Save(Path.Combine(RecoveryEvidence, "http-recovery.inventory.json"), recovered);
            Check(JsonNode.DeepEquals(seed, recovered), "HTTP recovery changed product paths, bytes or modes");
            Check(Run(HostDotnet, "bazel-bin/delivery.layout/App.dll").Trim() == "9", "Recovered app result");
            int files = seed.Count(item => item.Value?["sha256"] != null);
            Console.WriteLine($"Fresh read-only recovery reused {groups.Length} Sync and Build actions each and matched {files} output files.");
        });
    }

    private JsonObject GroupOutputInventory(JsonNode[] actions)
    {
        string execRoot = BazelStdout("info", "execution_root").Trim();
        // Walk the declared outputs, since Bazel puts transient command inputs beside them.
        var paths = actions.Where(action => (string?)action["mnemonic"] is
                "MSBuildSyncPrepare" or "MSBuildGraphContract" or "MSBuildGraph" or "MSBuildGraphLayout")
            .SelectMany(action => action["listedOutputs"]!.AsArray())
            .Select(path => path!.GetValue<string>());
        var result = new JsonObject();
        foreach (string path in paths.Order(StringComparer.Ordinal))
        {
            string output = Path.Combine(execRoot, path);
            // Empty staging directories in a tree may be absent in remote materialization.
            IEnumerable<string> entries = Directory.Exists(output)
                ? Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories).Prepend(output)
                : [output];
            foreach (string entry in entries)
            {
                var item = new JsonObject { ["mode"] = FileModeBits(entry) & 511 };
                if (!Directory.Exists(entry))
                    item["sha256"] = Hash(entry);
                result.Add(Path.GetRelativePath(execRoot, entry), item);
            }
        }
        return result;
    }
}
