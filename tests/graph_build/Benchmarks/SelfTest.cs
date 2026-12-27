using System.IO.Compression;

internal sealed partial class Qualification
{
    private static void Reject(Action action, string expected)
    {
        try { action(); }
        catch (InvalidDataException error) when (error.Message.Contains(expected)) { return; }
        throw new InvalidOperationException("Expected refusal containing " + expected);
    }

    private void SelfTest() => Temporary(folder =>
    {
        var root = Combine(folder, "fixture");
        Generate(root, [2, 2], 1, Rules, split: true);
        Require(Digest(Combine(root, "Leaf0/Payload.bin")) == "e0d0ce5b7562a183e69d8f5e946527dd66df1fe5c72882bb3ffa59caf3c77758", "Payload changed");
        var projects = Read(Combine(root, "contract.json"))["Projects"]!.AsObject();
        Require(projects.Count == 7 && projects[Entry]!["DependencyCopies"]!.AsObject().Count == 12
            && Groups([2, 2]).Values.SelectMany(x => x).Order().SequenceEqual(projects.Select(p => p.Key).Order()), "Fan-out ownership");
        Require(Cases([.. Enumerable.Repeat(8, 8)]).Select(x => x.Item2).SequenceEqual([80, 80, 81, 89, 89]), "Shared leaf value");
        Reject(() => ArchiveSdk(root, Combine(root, "global.json"), true), "pinned");
        Reject(() => Inside(root, "../unexpected"), "Outside workspace");
        Reject(() => Replace("twice twice", "twice", "after", true), "Invalid edit anchor");
        var graph = JsonNode.Parse("""{"projects":[{"path":"Entry/Entry.csproj"}]}""")!;
        var original = Inputs(root, graph);
        string code = Combine(root, "Entry/Code.cs"), text = File.ReadAllText(code);
        File.WriteAllText(code, "changed");
        Require(!JsonNode.DeepEquals(original, Inputs(root, graph)), "Undetected source mutation");
        File.WriteAllText(code, text);
        Directory.CreateDirectory(Combine(root, "Entry/obj"));
        Require(!JsonNode.DeepEquals(original, Inputs(root, graph)), "Undetected new output directory");
        Directory.CreateDirectory(Combine(root, ".nuget"));
        Reject(() => Inputs(root, graph), "escaped the sandbox");

        string output = Directory.CreateDirectory(Combine(folder, "target.graph")).FullName;
        Directory.CreateDirectory(Combine(output, "extras"));
        File.WriteAllText(Combine(output, "extras/report.json"), "app");
        File.WriteAllText(Combine(output, "report.binlog"), "internal");
        Write(Combine(output, "report.json"), new { compilerTasks = 2, operations = new { sdkHash = 7, other = 1 } });
        Require(Bytes(output) == 3, "Only exclude root diagnostics");
        Directory.CreateSymbolicLink(Combine(output, "linked"), Combine(output, "extras"));
        File.CreateSymbolicLink(Combine(output, "link.txt"), "extras/report.json");
        Require(Bytes(output) == 3 + "extras/report.json".Length, "Incorrect symlink byte count");
        string profile = Combine(folder, "trace.gz");
        using (var stream = new GZipStream(File.Create(profile), CompressionMode.Compress))
            JsonSerializer.Serialize(stream, new { traceEvents = new[]
            {
                new { cat = "action processing", name = "SourceSdkLayout sdk", dur = 1 },
                new { cat = "action processing", name = "MSBuildGraph dir/target.graph/result", dur = 123000 },
                new { cat = "other", name = "MSBuildGraph missing.graph/result", dur = 0 }
            } });
        var actions = new List<string>();
        var row = Actions(profile, folder, actions).Single();
        Require(actions is ["SourceSdkLayout sdk"] && (int)row["compilerTasks"]! == 2 && (double)row["actionSeconds"]! == .123
            && row["operations"]!.AsObject().Count == 1 && (int)row["operations"]!["sdkHash"]! == 7, "Profile metrics");
        var auto = new Qualification
        {
            simulate = start =>
            {
                if (start.FileName == Python) return new Result(0, "");
                Require(start.ArgumentList.Contains("--partition-report"), "Missing partition report");
                return new Result(0, """PROJECT_SYNC_PARTITIONS {"projects":[{"path":"Entry/Entry.csproj"}],"plan":{"groups":null}}""");
            }
        };
        var whole = auto.Prepare(Combine(folder, "auto"), [2, 2], 0, "auto", false, null, true, false, false, false);
        Require((string)whole["benchmarkGroups"]!["grouped"]![0]! == Entry, "Automatic whole graph plan");
        using var server = Interactive(Python, Host, "cache", Combine(folder, "cache"));
        try
        {
            Require(int.Parse(Receive(server)) > 0 && (int)Phase(server, false)["cacheBytes"]! == 0 &&
                (int)Phase(server, true)["uploads"]! == 0, "Cache phase statistics");
        }
        finally { Close(server); }
        foreach (string mode in new[] { "current", "legacy", "components" }) TestProducer(Combine(folder, mode), mode);
        Console.WriteLine("PASS graph benchmark controls");
    });

    private void TestProducer(string folder, string mode)
    {
        string seed = Directory.CreateDirectory(Combine(folder, "seed")).FullName;
        string root = Directory.CreateDirectory(Combine(folder, "consumer")).FullName;
        var receipt = new JsonObject { ["platform"] = "linux-arm64", ["sourceRevision"] = Revision };
        string[] sources = ["sources.tar"];
        if (mode == "components")
        {
            receipt["components"] = new JsonObject { ["sdk"] = new JsonArray() };
            sources = ["component_action.bzl", "component_sdk.sh", "component_sdk.tar"];
        }
        foreach (string file in sources.Concat(ProducerFiles)) File.WriteAllText(Combine(seed, file), "");
        Write(Combine(seed, "acquisition.json"), receipt);
        File.WriteAllText(Combine(seed, "MODULE.bazel"), $"local_path_override(module_name=\"rules_msbuild\",path={Literal(Rules)})\nregister_toolchains(\"//:produced_managed_registered\")\n");
        File.WriteAllText(Combine(seed, "MODULE.bazel.lock"), "seed");
        File.WriteAllText(Combine(seed, "BUILD.bazel"), "load(\":sdk_declarations.bzl\", \"sdk_targets\")\nsdk_targets(sdk_version=\"11.0.100\",runtime_version=\"11.0.0\",architecture=\"arm64\",managed_only=True)\n");
        if (mode == "current") File.Copy(Combine(Rules, "tests/source_sdk/sdk_declarations.bzl"), Combine(seed, "sdk_declarations.bzl"));
        Directory.CreateDirectory(Combine(seed, "bazel-bin"));
        File.WriteAllText(Combine(root, "BUILD.bazel"), "app_graph(name=\"grouped\")\n");
        Require(JsonNode.DeepEquals(SourceSdk(root, seed), receipt), "Producer receipt");
        string build = File.ReadAllText(Combine(root, "BUILD.bazel"));
        Run(root, ["-c", "import ast; ast.parse(open('BUILD.bazel').read())"], executable: Python);
        Require(build.Contains("sdk_targets(sdk_version=") && build.Contains("managed_only=True") && build.Contains("app_graph(name=\"grouped\")")
            && File.ReadAllText(Combine(root, "MODULE.bazel")).Contains("produced_managed_registered"), "Producer declarations");
        File.WriteAllText(Combine(root, "MODULE.bazel.lock"), "consumer");
        Require(!Directory.Exists(Combine(root, "bazel-bin")) && File.ReadAllText(Combine(seed, "MODULE.bazel.lock")) == "seed", "Inherited producer state");
        Require(sources.All(file => Resolved(Combine(root, file)) == Combine(seed, file)), "Copied producer input");
        var macro = Combine(root, "sdk_declarations.bzl");
        Require(mode == "current" ? Digest(macro) == Digest(Combine(seed, "sdk_declarations.bzl")) : !File.Exists(macro), "Optional producer macros");
    }
}
