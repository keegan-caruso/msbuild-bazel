internal sealed partial class Scenario
{
    private void Notargets()
    {
        const string proof = "Utility/out/proof.txt", copy = "Consumer/bin/Release/net10.0/proof.txt";
        const string utility = "Utility/Utility.proj", empty = "Empty/Empty.csproj";
        string[] products = [proof, "Library/bin/Release/net10.0/Library.dll", "Library/bin/Release/net10.0/Library.pdb",
            "Consumer/bin/Release/net10.0/Consumer.dll", "Consumer/bin/Release/net10.0/Consumer.pdb", copy];
        Copy("BUILD.bazel.in", BuildFile);
        var (_, baseline) = SdkBaseline(products, utility: true);
        Append(BuildFile, """

            load(":graph.generated.bzl", "app_graph")
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_output")
            app_graph(name="graph", linux_stable_paths=True)
            msbuild_graph_output(name="proof", graph=":graph", path="Utility/out/proof.txt")

            """);
        string[] options = [Sandbox];
        void Build(string row, string value, bool consumer = false)
        {
            SdkBuild(row, options, null, row == "input-edit" ? ["MSBuildGraphRestore"] : []);
            Check(File.ReadLines(GraphWorkspace + "/" + proof).First() == value, row);
            if (consumer) Check(Hash(GraphWorkspace + "/" + proof) == Hash(GraphWorkspace + "/" + copy), row);
        }
        Build("seed", "42");
        Check(baseline == SdkDigests(GraphWorkspace, "seed", products), "NoTargets product parity");
        var contract = Json(Contract);
        var projects = contract["Projects"]!.AsObject();
        Check(projects.Count == 5, "NoTargets graph size");
        var text = Read("graph.generated.bzl");
        foreach (var project in new[] { utility, empty })
        {
            var row = projects[project]!["Configurations"]![0]!;
            Check(row["OutputDirectories"]!.AsArray().Count == 0 && !(bool)row["ReferenceBoundary"]!, project);
            Check(JsonNode.DeepEquals(row["OutputFiles"], project == utility ? new JsonArray(proof) : new JsonArray()), project);
            Check(!text.Contains(Path.GetFileName(project) + "|net10.0"), project);
        }
        Check(contract["Restore"]!["Outputs"]!.AsArray().Any(p => (string?)p == "Utility/obj/project.assets.json"), "Utility assets");
        foreach (var path in new[] { "Utility/bin", "Empty/bin", "Utility/input.txt" })
            Check(!Path.Exists(GraphWorkspace + "/" + path), path);

        Replace(BuildFile, Stable, Stable + ", profile_build=True");
        Build("replay", "42", true);
        Write("Utility/input.txt", "43\n");
        Build("input-edit", "43", true);
        var before = Hash(GraphWorkspace + "/" + copy);
        Write(LibraryCode, "public class Library { public static int Value() => 2; }\n");
        Build("dependency-edit", "43", true);
        Check(before != Hash(GraphWorkspace + "/" + copy), "Stale dependency product");
        SdkEntry("dirs.proj", utility);
        PackageSync();
        Build("direct-entry", "43");
        SdkEntry(utility, empty);
        PackageSync();
        Bazel("build", "//:graph", Sandbox);
        Check((int)Json(GraphReport)["evaluatedProjects"]! == 1, "Empty project graph");
        SdkEntry(empty, utility);
        PackageSync();

        var mappings = Read("mappings.json");
        void Map(Action<JsonObject> update)
        {
            var data = JsonNode.Parse(mappings)!;
            update(data["projects"]![utility]!.AsObject());
            Save("mappings.json", data);
        }
        Map(p => p.Remove("documents"));
        Contains(Fails("run", "//:sync"), "custom targets/tasks require reviewed documents");
        Map(p => p["compilerReference"] = proof);
        Contains(Fails("run", "//:sync"), "configured managed DLL producer");
        Write("mappings.json", mappings);
        Replace("global.json", "3.7.0", "99.0.0");
        Contains(Fails("run", "//:sync"), "Microsoft.Build.NoTargets");
        Replace("global.json", "99.0.0", "3.7.0");
        Map(p => p["outputFiles"] = new JsonArray("Utility/out/missing.txt"));
        PackageSync();
        Contains(Fails("build", "//:proof", Sandbox), "Missing declared output file");
        Write("mappings.json", mappings);
        PackageSync();
        Bazel("clean");
        options = [Sandbox, "--remote_cache=", "--disk_cache="];
        Build("uncached", "43");
    }
}
