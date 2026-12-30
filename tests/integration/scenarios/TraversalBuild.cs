using System.IO.Compression;

internal sealed partial class Scenario
{
    void TraversalEdits(string sdk)
    {
        void Reused(string row, params string[] mnemonics)
        {
            var metrics = Actions($"{Temp}/{row}.bep").First(a => a["buildMetrics"] != null)["buildMetrics"]!;
            foreach (var action in metrics["actionSummary"]!["actionData"]?.AsArray() ?? [])
                if (mnemonics.Contains(action!["mnemonic"]!.ToString()))
                    Check(int.Parse(action["actionsExecuted"]?.ToString() ?? "0") == 0, $"{row}: {action}");
        }
        Replace(BuildFile, AppGraph + ")", AppGraph + ", debug_binlog=True)");
        TraversalRun("binlog-fresh");
        TraversalPrepared();
        TraversalRun("no-op");
        Reused("no-op", "MSBuildGraph", "MSBuildGraphRestore");
        string original = Read(TCode);
        foreach (var edit in new[] { "body", "api" })
        {
            var extra = edit == "api" ? " public static int Extra() => 3;" : "";
            Write(TCode, $"public class Library {{ public static int Value() => 2;{extra} }}\n");
            Copy(TCode, TraversalRaw + "/" + TCode);
            TraversalRun(edit, 2);
            var compiled = TraversalCompilation(sdk);
            Save($"{Temp}/{edit}-compiled.json", compiled);
            Copy(GraphReport, $"{Temp}/{edit}-report.json");
            Check(compiled.Count == 3, "Expected three compilations after " + edit);
            TraversalPrepared();
            Check((int)Json(GraphReport)["evaluatedProjects"]! >= 3, "Missing evaluations after " + edit);
            Reused(edit, "MSBuildGraphRestore");
            TraversalMsbuild(sdk, TraversalRaw, "Build", extra: $"-bl:/__rules_msbuild_graph/scratch/{edit}.binlog;ProjectImports=None");
            Save($"{Temp}/{edit}-raw-compiled.json", TraversalCompilation(sdk, $"{TraversalRaw}-scratch/{edit}.binlog"));
            Check(TraversalProducts(TraversalRaw).SequenceEqual(TraversalProducts(GraphWorkspace)), "Edited products differ for " + edit);
        }
        Replace(BuildFile, ", debug_binlog=True", "");
        Write(TCode, original);
        TraversalRun("restored-edits");
        Replace(DirectoryProps, "latest", "preview");
        Contains(Fails("run", "//:app", Sandbox), "Graph definition changed");
        TraversalSync();
        TraversalRun("import-edit");
        TraversalPrepared();
        Replace(DirectoryProps, "preview", "latest");
        TraversalSync();
        TraversalRun("restored-import");
    }

    void TraversalTargets(string sdk)
    {
        TraversalSync();
        Replace(BuildFile, AppGraph + ")", AppGraph + ", target=\"Pack\")");
        Bazel("build", "//:graph", Sandbox);
        TraversalPrepared();
        Copy(TCode, TraversalRaw + "/" + TCode);
        TraversalMsbuild(sdk, TraversalRaw, "Pack");
        foreach (string path in new[] { "src/Library", "src/App", "tests/Tests" })
        {
            string package = $"{path}/bin/Release/{Path.GetFileName(path)}.1.0.0.nupkg";
            string[] Payload(string root)
            {
                using var zip = ZipFile.OpenRead(root + "/" + package);
                return zip.Entries.Where(e => e.FullName.EndsWith(".nuspec") || e.FullName.StartsWith("lib/"))
                    .Select(e =>
                    {
                        using var stream = e.Open();
                        return e.FullName + " " + Convert.ToHexStringLower(SHA256.HashData(stream));
                    }).Order().ToArray();
            }
            Check(Payload(TraversalRaw).SequenceEqual(Payload(GraphWorkspace)), "Package payload differs for " + package);
        }
        Append(BuildFile, """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_output")
            msbuild_graph_output(name="library_package", graph=":graph", path="src/Library/bin/Release/Library.1.0.0.nupkg")
            """ + "\n");
        Bazel("build", "//:library_package", Sandbox);
        Replace(BuildFile, "target=\"Pack\"", "target=\"Pack\", debug_binlog=True");
        Bazel("build", "//:library_package", Sandbox);
        TraversalPrepared();
        Check(TraversalCompilation(sdk).Count == 3, "Expected three compilations on fresh Pack");

        Replace(BuildFile, "target=\"Pack\", debug_binlog=True", "target=\"Publish\"");
        TraversalRun("publish");
        TraversalTest();
        TraversalMsbuild(sdk, TraversalRaw, "Publish");
        var published = TraversalProducts(GraphWorkspace, true);
        Check(published.SequenceEqual(TraversalProducts(TraversalRaw, true)), "Publish differs from MSBuild");
        Bazel("clean");
        WorkerRun(1, flags: [.. WorkerFlags, "--build_event_json_file=" + Temp + "/publish-uncached.bep"]);
        TraversalPrepared();
        Check(published.SequenceEqual(TraversalProducts(GraphWorkspace, true)), "Uncached Publish differs");
    }
}
