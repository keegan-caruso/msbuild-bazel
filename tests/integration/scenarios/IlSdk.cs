internal sealed partial class Scenario
{
    public void IlSdk()
    {
        const string code = "Library/Code.il";
        Copy("BUILD.bazel.in", "BUILD.bazel");
        Replace(BuildFile, "\"msbuild_sync\", ", "");
        Write(BuildFile, "load(\"@rules_msbuild//msbuild/testing:defs.bzl\", \"msbuild_sync\")\n" +
            Read(BuildFile).Replace("msbuild_sync(", "msbuild_sync(qualification = \"restore\", "));
        Bazel("run", "//:update_packages", "--", "--check");
        var original = Read(code);
        string[] products = ["App/bin/Release/net10.0/App.dll", "App/bin/Release/net10.0/App.pdb", "Library/bin/Release/net10.0/Library.dll"];
        var (_, ordinary) = SdkBaseline(products);
        var authored = Read(BuildFile);
        Exercise(resolve: false);

        // Reference selection changes Sync only. Both modes must match the
        // same independently restored ordinary and graph MSBuild products.
        Write(BuildFile, authored.Replace("qualification = \"restore\"", "qualification = \"auto\""));
        var mappings = Json("mappings.json");
        mappings["projectDefaults"]!["referenceBoundary"] = true;
        Save("mappings.json", mappings);
        PackageSync(check: false);
        Exercise(resolve: true);

        void Exercise(bool resolve)
        {
            string Row(string name) => (resolve ? "resolved-" : "explicit-") + name;
            DeclareSdkApp("il_consumer");
            string[] options = [Sandbox];
            void Build(string row, int expected) =>
                SdkBuild(Row(row), options, $"IL:{expected}", row is "body" or "stack" or "api" ? ["MSBuildGraphRestore"] : []);

            Build("seed", 1);
            Check(ordinary == SdkDigests(GraphWorkspace, Row("seed"), products), "IL product parity");
            Check(!File.Exists(GraphWorkspace + "/Library/obj/Release/net10.0/ref/Library.dll"), "Unexpected IL reference assembly");
            Build("noop", 1);
            Build("replay", 1);
            Replace(code, "ldc.i4.1", "ldc.i4.2");
            Build("body", 2);
            Replace(code, ".maxstack 1", ".maxstack 2");
            Build("stack", 2);
            Replace(code, "\n}", "\n  .method public static int32 Extra() cil managed { .maxstack 1 ldc.i4.3 ret }\n}");
            Build("api", 2);
            Replace(BuildFile, AppGraph, AppGraph + ", target=\"Publish\"");
            Build("publish", 2);
            options = SdkClean("il_consumer");
            Build("uncached", 2);
            Write(code, "invalid IL\n");
            Contains(Fails(["run", "//:app", ..options]), "error");
            Write(code, original);
            Build("recovery", 1);

            var inventory = Read(Inventory);
            var manifest = Json(Inventory);
            var packages = manifest["packages"]!.AsArray();
            foreach (var tool in packages.Where(p => p!["id"]!.ToString().EndsWith(".ilasm", StringComparison.OrdinalIgnoreCase)).ToList())
                packages.Remove(tool);
            Save(Inventory, manifest);
            Contains(Fails("run", "//:sync"), "runtime.linux-arm64.microsoft.netcore.ilasm");
            Write(Inventory, inventory);
            SdkEntry(AppProject, "Library/Library.ilproj");
            if (resolve) Replace("BUILD.bazel", "qualification = \"auto\"", "qualification = \"restore\"");
            Bazel("run", "//:sync");
            Bazel(["build", "//:graph", ..options]);
            Check((int)Json(GraphReport)["evaluatedProjects"]! == 1 && Json(Contract)["Projects"]!.AsObject().Single().Key == "Library/Library.ilproj",
                "IL root must evaluate only Library");
        }
    }
}
