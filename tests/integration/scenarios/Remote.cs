internal sealed partial class Scenario
{
    // Explicit two-host tests. Only the producer can write to the remote cache.
    private void Remote(string kind)
    {
        string Setting(string key) => Env($"{kind}_CACHE_{key}");
        string phase = Setting("PHASE"), url = Setting("URL"), seed = Setting("SEED");
        Check(phase is "producer" or "consumer" && url.Length > 0, $"Set {kind}_CACHE_PHASE and {kind}_CACHE_URL");
        bool consumer = phase == "consumer", complete = kind == "COMPLETE", proof = kind == "NOTARGETS";
        JsonNode? expected = consumer ? Json(seed) : null;
        string token = consumer ? (string)expected!["token"]! : Guid.NewGuid().ToString("N");
        Check(Regex.IsMatch(token, "^[a-f0-9]{32}$"), "Invalid producer token");
        int nodes = kind == "SDK" ? int.Parse(Setting("NODES")) : 3;
        string results = Env("TEST_UNDECLARED_OUTPUTS_DIR");
        Append(DirectoryProps, $"\n<!-- {kind} recovery token: {token} -->\n");
        if (complete)
        {
            Copy("import-state.xml", DirectoryTargets);
            var mappings = Json("mappings.json");
            mappings["projectDefaults"]!["documents"] = JsonSerializer.SerializeToNode(WorkerDocs(DirectoryTargets, "RecordImportState"));
            mappings["projects"] = JsonSerializer.SerializeToNode(new[] { TLibrary, "src/App/App.csproj", "tests/Tests/Tests.csproj" }
                .ToDictionary(p => p, _ => new { referenceBoundary = true }));
            Save("mappings.json", mappings);
        }
        Copy(BuildFile + ".in", BuildFile);
        WorkerSync();
        string project = kind == "SDK" ? "App/App.csproj" : "tests/Tests/Tests.csproj";
        string rule = proof ? "msbuild_graph_output" : "msbuild_graph_test";
        string argument = proof ? "path=\"Utility/out/proof.txt\"" : $"project=\"{project}\"";
        Append(BuildFile, $$"""

            load(":graph.generated.bzl", "app_graph")
            load("@rules_msbuild//msbuild:defs.bzl", "{{rule}}")
            app_graph(name="graph", linux_stable_paths=True, retain_intermediates={{complete}})
            {{rule}}(name="recovery", graph=":graph", {{argument}})
            """);
        if (complete)
        {
            Replace(GraphDefs, "        srcs = [", "        srcs = [\"cache-request.txt\",");
            Write("cache-request.txt", "seed");
            Shutdown();
        }

        string[] Options(string row) => [Sandbox, .. CacheOptions(url, row, consumer),
            .. complete ? new[] { "--spawn_strategy=linux-sandbox" } : Array.Empty<string>()];
        void Verify(string row)
        {
            string events = $"{Temp}/{row}.bep";
            string[] command = proof ? ["build"] : ["test", "--nocache_test_results", "--test_output=errors"];
            Bazel([..command, "//:recovery", ..Options(row), "--build_event_json_file=" + events]);
            string log = $"{Temp}/{row}.execution.json";
            var report = Json(GraphReport);
            Check((int)report["evaluatedProjects"]! >= nodes && !report.AsObject().ContainsKey("hits"), report.ToString());
            if (kind != "SDK") Check((bool)report["preparedRestore"]!, "Expected prepared Restore");
            if (!proof) Check(File.ReadLines(events).Any(l => JsonNode.Parse(l)!["testResult"] != null), "Missing test result");
            if (consumer && row == phase) RemoteHits(log, ("MSBuildGraph", 1));
            var files = complete ? InventoryFiles(GraphWorkspace, "bazel-bin/graph.graph/intermediates") : InventoryFiles(GraphWorkspace);
            Check(files.Count > 0, "No recovered files");
            if (proof) Check(Hash(GraphWorkspace + "/Utility/out/proof.txt") == Hash(GraphWorkspace + "/Consumer/bin/Release/net10.0/proof.txt"), "Proof copy");
            if (consumer && (row == phase || row == "fresh-build"))
                Check(JsonNode.DeepEquals(files, expected!["files"]), "Recovered bytes or modes differ");
            var record = new JsonObject { ["token"] = token, ["files"] = files };
            if (complete) VerifyComplete(row, log, results, record, expected);
            Save($"{results}/{row}.json", record);
        }
        Verify(phase);
        if (!consumer || !complete) return;
        WorkerClean();
        Write("cache-request.txt", "forced-recovery");
        Verify("fresh-build");
        Replace(TCode, "=> 1", "=> 2");
        Verify("body");
        Replace(TCode, "=> 2", "=> 2; public static int Added() => 3");
        Verify("api");
        Write(TCode, "#error IndependentRecoveryFailure\n");
        string error = Fails(["build", "//:graph", ..Options("error")]);
        Contains(error, "IndependentRecoveryFailure");
        Contains(error, "error CS1029");
        Write(TCode, "public class Library { public static int Value() => 3; }\n");
        Verify("failure-recovery");
        WorkerClean();
        Write("cache-request.txt", "fresh-failure-control");
        Verify("failure-fresh");
    }

    private void VerifyComplete(string row, string log, string results, JsonObject record, JsonNode? expected)
    {
        foreach (string project in new[] { "src/Library", "src/App", "tests/Tests" })
            Check(Read($"bazel-bin/graph.graph/intermediates/{project}/obj/Release/net10.0/import-state.txt").Trim() == "True", project);
        var actions = Actions(log);
        JsonNode[] Select(string name) => actions.Where(a => (string?)a["mnemonic"] == name).ToArray();
        bool Hit(JsonNode a) => (bool?)a["cacheHit"] == true;
        JsonNode? Summary(JsonNode[] rows) => JsonSerializer.SerializeToNode(rows.Select(a => new { cacheHit = Hit(a), runner = (string?)a["runner"] }));
        var restore = Select("MSBuildGraphRestore");
        var graph = Select("MSBuildGraph");
        Check(Select("TestRunner").Any(a => !Hit(a)), "Tests must execute afresh");
        Check(graph.Length == 1 && Hit(graph[0]) == (row == "consumer"), "Unexpected graph execution " + row);
        record["machine"] = Environment.MachineName;
        record["workspace"] = Consumer;
        record["case"] = row;
        record["restore"] = Summary(restore);
        record["graph"] = Summary(graph);
        if (expected == null)
        {
            Check(restore.Length == 1 && !Hit(restore[0]), "Expected producer Restore");
            return;
        }
        Check((string)expected["machine"]! != Environment.MachineName && (string)expected["workspace"]! != Consumer,
            "Require an independent relocated consumer");
        if (row is "consumer" or "fresh-build")
        {
            RemoteHits(log, ("MSBuildGraphRestore", 1));
            return;
        }
        Check(restore.All(Hit), "Unexpected Restore after edit");
        bool Changed(string path) => !JsonNode.DeepEquals(record["files"]![path], expected["files"]![path]);
        Check(Changed("src/Library/obj/Release/net10.0/ref/Library.dll") == (row == "api"), "Reference boundary " + row);
        if (row != "api") Check(Changed("src/Library/bin/Release/net10.0/Library.dll"), "Library edit " + row);
        if (row == "failure-fresh")
            Check(JsonNode.DeepEquals(record["files"], Json(results + "/failure-recovery.json")["files"]), "Failure recovery parity");
    }
}
