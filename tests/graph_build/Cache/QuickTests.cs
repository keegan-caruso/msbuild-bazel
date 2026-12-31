internal sealed partial class Qualification
{
    internal static void QuickTest(string tempDirectory)
    {
        var execution = Combine(tempDirectory, "remote.json");
        const string local = "linux-sandbox", hit = "remote cache hit";
        foreach (var (strategy, graphRunner, testRunner, cached, error) in new (string, string, string, bool?, string?)[]
        {
            ("remote", "remote", "remote", null, null), ("remote", "remote", "remote", true, "TestRunner"),
            ("remote", "remote", local, false, "TestRunner"), ("recover", "remote", local, false, "MSBuildGraph"),
            ("recover", hit, local, false, null), ("recover", hit, local, true, "TestRunner")
        })
        {
            var action = new JsonObject { ["mnemonic"] = "MSBuildGraph", ["runner"] = graphRunner, ["digest"] = new JsonObject { ["hash"] = "key" } };
            action["commandArgs"] = new JsonArray(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet", "ArtifactTools.dll", "graph");
            var forced = new JsonObject { ["mnemonic"] = "TestRunner", ["runner"] = testRunner };
            if (graphRunner == hit) action["cacheHit"] = true;
            if (cached.HasValue) forced["cacheHit"] = cached.Value;
            File.WriteAllText(execution, action.ToJsonString() + "\n" + forced.ToJsonString());
            string Validate() => RemoteActions(execution, strategy, cold: false);
            if (error == null) Require(Validate() == "key", "Remote graph digest omitted for " + strategy);
            else Reject(() => Validate(), "unexpected " + error);
        }

        var path = Combine(tempDirectory, "report.json");
        var seed = JsonNode.Parse("""{"revision":"revision","nonce":"nonce","inputTree":{},"toolchainPins":{}}""")!.AsObject();
        var graph = JsonNode.Parse("""
            {"mnemonic":"MSBuildGraph","commandArgs":["a+b","é"],"inputs":[{"path":"p","digest":"d"}],
             "listedOutputs":[],"environmentVariables":[]}
            """)!.AsObject();
        const string digest = "24507e2ed708ea4f963b790219ccce0d729d2d0cb0a006a3e9e0ed9e2a6f9515";
        var log = Combine(tempDirectory, "execution.json");
        Write(log, graph);
        Require(SeedDigest(seed, path) == digest, "Legacy workload digest");
        File.Delete(log);
        seed["workloadSha256"] = digest;
        Require(SeedDigest(seed, path) == digest, "Compact seed handoff");
        seed["workloadSha256"] = digest.ToUpperInvariant();
        Reject(() => SeedDigest(seed, path));
        graph["inputs"]![0]!["digest"] = "other";
        Require(Workload(seed, graph) != digest, "Input digest omitted from workload");

        var artifact = JsonNode.Parse("""{"app.dll":{"sha256":"bytes","mode":365}}""")!.AsObject();
        Require(Compare(artifact, artifact) == 1, "Output entries");
        Reject(() => Compare(artifact, new JsonObject()));
        foreach (var (field, value) in new (string, JsonNode)[] { ("mode", 292), ("sha256", "different") })
        {
            var changed = artifact.DeepClone().AsObject();
            changed["app.dll"]![field] = value;
            Reject(() => Compare(artifact, changed));
        }
        if (!OperatingSystem.IsWindows())
        {
            var root = Directory.CreateDirectory(Combine(tempDirectory, "graph")).FullName;
            var workspace = Directory.CreateDirectory(Combine(root, "workspace")).FullName;
            File.WriteAllText(Combine(root, "report.json"), """{"evaluatedProjects":3}""");
            File.WriteAllText(Combine(root, "ignored.params"), "local only");
            File.WriteAllText(Combine(workspace, "app.dll"), "bytes");
            File.CreateSymbolicLink(Combine(workspace, "link"), "app.dll");
            var sync = new JsonObject { ["mnemonic"] = "MSBuildSyncPrepare" };
            var bootstrap = new JsonObject { ["mnemonic"] = "MSBuildGraphBootstrap" };
            var test = JsonNode.Parse("""{"mnemonic":"TestRunner","commandArgs":["bin/test-setup.sh"]}""")!.AsObject();
            graph["listedOutputs"] = new JsonArray("graph/workspace", "graph/report.json");
            var runner = graph["inputs"]![0]!;
            runner["path"] = "bazel-out/runner.runner/GraphBuild.dll";
            runner["digest"] = new JsonObject { ["hash"] = digest };
            var report = new JsonObject { ["phases"] = new JsonObject() };
            JsonObject Check(string step) => CheckLocal(report, [sync, bootstrap, graph, test], root, step);
            Check("seed");
            sync["cacheHit"] = true;
            graph["cacheHit"] = true;
            bootstrap["cacheHit"] = true;
            var tree = Check("consumer");
            Require(tree.Count == 4 && (string?)tree["workspace/link"]!["link"] == "app.dll" &&
                (string?)tree["workspace/app.dll"]!["sha256"] == Digest(Combine(workspace, "app.dll")), "Declared graph tree");
            foreach (var (phase, testHit, graphHit, bootstrapHit, error) in new (string, bool, bool, bool, string?)[]
            {
                ("consumer", true, true, true, "Forced test"), ("consumer", false, false, true, "graph action"),
                ("edit", false, false, true, "runner cache"), ("edit", false, false, false, null),
                ("edit", false, true, false, "graph action")
            })
            {
                test["cacheHit"] = testHit;
                graph["cacheHit"] = graphHit;
                bootstrap["cacheHit"] = bootstrapHit;
                if (error == null) Check(phase);
                else Reject(() => Check(phase), error);
            }
            graph["cacheHit"] = false;
            runner["digest"]!["hash"] = new string('f', 64);
            Reject(() => Check("edit"));
        }
        try { QuickRun(true, ["action", tempDirectory, "--rules", tempDirectory, "--revision", new string('a', 40), "--nonce", "nonce"]); }
        catch (ArgumentException e) when (e.Message.Contains("--seed is required")) { return; }
        throw new InvalidOperationException("Missing action seed was not rejected");
    }
}
