internal sealed partial class Qualification
{
    internal static void QuickTest(string tempDirectory)
    {
        static void Reject(Action check)
        {
            try { check(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Accepted mismatched recovery evidence");
        }
        var execution = Combine(tempDirectory, "remote.json");
        var action = new JsonObject { ["mnemonic"] = "MSBuildGraph", ["runner"] = "remote", ["digest"] = new JsonObject { ["hash"] = "key" } };
        var forced = new JsonObject { ["mnemonic"] = "TestRunner", ["runner"] = "remote" };
        string Validate(string strategy)
        {
            File.WriteAllText(execution, action.ToJsonString() + "\n" + forced.ToJsonString());
            return RemoteActions(execution, strategy, true, false);
        }
        Require(Validate("remote") == "key", "Remote graph digest omitted");
        forced["cacheHit"] = true;
        Reject(() => Validate("remote"));
        forced["cacheHit"] = false;
        forced["runner"] = "linux-sandbox";
        Reject(() => Validate("remote"));
        Reject(() => Validate("recover"));
        action["runner"] = "remote cache hit";
        action["cacheHit"] = true;
        Require(Validate("recover") == "key", "Cache recovery");
        forced["cacheHit"] = true;
        Reject(() => Validate("recover"));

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
        var changed = artifact.DeepClone().AsObject();
        changed["app.dll"]!["mode"] = 292;
        Reject(() => Compare(artifact, changed));
        changed = artifact.DeepClone().AsObject();
        changed["app.dll"]!["sha256"] = "different";
        Reject(() => Compare(artifact, changed));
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
            test["cacheHit"] = true;
            Reject(() => Check("consumer"));
            test["cacheHit"] = false;
            graph["cacheHit"] = false;
            Reject(() => Check("consumer"));
            Reject(() => Check("edit"));
            bootstrap["cacheHit"] = false;
            Check("edit");
            graph["cacheHit"] = true;
            Reject(() => Check("edit"));
            graph["cacheHit"] = false;
            runner["digest"]!["hash"] = new string('f', 64);
            Reject(() => Check("edit"));
        }
        try { QuickRun(true, ["action", tempDirectory, "--rules", tempDirectory, "--revision", new string('a', 40), "--nonce", "nonce"]); }
        catch (ArgumentException e) when (e.Message.Contains("--seed is required")) { return; }
        throw new InvalidOperationException("Missing action seed was not rejected");
    }
}
