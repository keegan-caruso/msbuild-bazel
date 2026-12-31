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
        Require(RuntimeVersion(SourceSdkVersion) == "11.0.1" && RuntimeVersion(RetainedArchiveSdkVersion) == "11.0.0",
            "Current source and retained archive runtime identities differ");
        var root = Combine(folder, "fixture");
        // The portable graph controls also run where .NET lacks SHAKE256.
        int kib = OperatingSystem.IsLinux() || System.Security.Cryptography.Shake256.IsSupported ? 1 : 0;
        Generate(root, [2, 2], kib, Rules, split: true);
        string payload = Combine(root, "Leaf0/Payload.bin");
        Require(kib == 0 ? new FileInfo(payload).Length == 0 :
            Digest(payload) == "e0d0ce5b7562a183e69d8f5e946527dd66df1fe5c72882bb3ffa59caf3c77758" &&
            Digest(Combine(root, "Leaf1/Payload.bin")) == "c7ffb36b2c3948ed580e9a927ff36ec65ea4f3ad19328296cdb4b949718e002d", "Payload changed");
        var sourceFixture = Combine(folder, "source-fixture");
        Generate(sourceFixture, [1, 1], 0, Rules, sdkVersion: SourceSdkVersion);
        foreach (var (path, version) in new[] { (root, ReleaseSdkVersion), (sourceFixture, SourceSdkVersion) })
            Require((string?)Read(Combine(path, "global.json"))["sdk"]!["version"] == version &&
                (string?)Read(Combine(path, "contract.json"))["SdkVersion"] == version, "SDK selection differs from the contract");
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
        Write(Combine(output, "report.json"), new { compilerTasks = 2, buildNodeEvaluations = 0 });
        Require(Bytes(output) == 3, "Only exclude root diagnostics");
        Directory.CreateSymbolicLink(Combine(output, "linked"), Combine(output, "extras"));
        File.CreateSymbolicLink(Combine(output, "link.txt"), "extras/report.json");
        Require(Bytes(output) == 3 + "extras/report.json".Length, "Incorrect symlink byte count");
        string profile = Combine(folder, "trace.gz");
        using (var stream = new GZipStream(File.Create(profile), CompressionMode.Compress))
            JsonSerializer.Serialize(stream, new { traceEvents = new object[]
            {
                new { cat = "action processing", name = "SourceSdkLayout sdk", dur = 1 },
                new { cat = "action processing", name = "MSBuildGraph dir/target.graph/result", dur = 123000 },
                new { cat = "action processing", name = "Qualifying declared MSBuild graph @@//:contract", args = new { mnemonic = "MSBuildSyncPrepare" }, dur = 1000 },
                new { cat = "action processing", name = "RuntimeSourceProjection source", dur = 2000 },
                new { cat = "action processing", name = "RuntimeGraphSync graph", dur = 3000 },
                new { cat = "other", name = "MSBuildGraph missing.graph/result", dur = 0 }
            } });
        var actions = new List<string>();
        var row = Actions(profile, folder, actions).Single();
        Require(actions is ["SourceSdkLayout sdk"] && (int)row["compilerTasks"]! == 2 && (double)row["actionSeconds"]! == .123
            && (int)row["buildNodeEvaluations"]! == 0 && !row.ContainsKey("operations"), "Profile metrics");
        var spans = SyncSpans(profile);
        Require(spans.Count == 3 && spans["MSBuildSyncPrepare"] is [.001] && spans["RuntimeSourceProjection"] is [.002]
            && spans["RuntimeGraphSync"] is [.003], "Sync trace spans");
        var auto = new Qualification
        {
            simulate = start =>
            {
                Require(start.ArgumentList.Contains("--partition-report"), "Missing partition report");
                return new Result(0, """PROJECT_SYNC_PARTITIONS {"projects":[{"path":"Entry/Entry.csproj"}],"plan":{"groups":null}}""");
            }
        };
        var whole = auto.Prepare(Combine(folder, "auto"), [2, 2], 0, "auto", false, null, true, false, false, false);
        Require((string)whole["benchmarkGroups"]!["grouped"]![0]! == Entry, "Automatic whole graph plan");
        using var server = CacheServer.Local(Combine(folder, "cache"), 1L << 30);
        Require((long)Phase(server, false)["cacheBytes"]! == 0 &&
            (int)Phase(server, true)["uploads"]! == 0, "Cache phase statistics");
        TestMeasurement(folder);
        TestSynthetic(folder);
        TestIncrementalLayouts(Combine(folder, "incremental"));
        TestProducer(Combine(folder, "current"));
        Console.WriteLine("PASS graph benchmark controls");
    });

    private void TestMeasurement(string folder)
    {
        foreach (string command in new[] { "/sdk/csc", "/sdk/vbc", "/sdk/VBCSCompiler", "/sdk/dotnet\0/sdk/vbc.dll", "dotnet\0exec\0/sdk/VBCSCompiler.dll" })
            Require(ProcessTree.Role(command) == "compiler", "Compiler attribution");
        Require(ProcessTree.Role("/bin/cp\0/sdk/csc\0/sdk/vbc.dll") == "other" &&
            ProcessTree.Role("dotnet\0GraphBuild.dll\0/sdk/csc.dll") == "graph", "Compiler inputs counted as processes");

        string proc = Combine(folder, "proc");
        void ProcessRow(int pid, int parent, long pages, string command)
        {
            string directory = Directory.CreateDirectory(Combine(proc, pid.ToString())).FullName;
            File.WriteAllText(Combine(directory, "stat"), $"{pid} (a ) name) R {parent} {string.Concat(Enumerable.Repeat("0 ", 19))}{pages}");
            File.WriteAllText(Combine(directory, "cmdline"), command);
        }
        const int page = 16384;
        ProcessRow(10, 1, 9, "/bin/java");
        ProcessRow(11, 10, 7, "dotnet\0exec\0/x/GraphBuild.dll");
        ProcessRow(12, 11, 5, "dotnet\0restore\0secret.csproj");
        ProcessRow(13, 11, 6, "dotnet\0/x/csc.dll");
        ProcessRow(14, 1, 100, "unrelated");
        Directory.CreateDirectory(Combine(proc, "15"));
        var tree = new ProcessTree();
        tree.Sample(99, proc, page);
        Require(tree.samples == 0 && tree.peakSummedRssBytes == null, "Missing root");
        tree.Sample(10, proc, page);
        ProcessRow(11, 10, 8, "dotnet\0GraphBuild.dll");
        ProcessRow(12, 1, 5, "dotnet\0restore");
        tree.Sample(10, proc, page);
        var peak = tree.bytesByRoleAtPeak;
        Require(tree.samples == 2 && tree.peakSummedRssBytes == 27 * page && tree.processesAtPeak == 4 &&
            peak["bazel"] == 9 * page && peak["graph"] == 7 * page && peak["restore"] == 5 * page && peak["compiler"] == 6 * page &&
            tree.peakBytesByRole["graph"] == 8 * page && !Literal(tree).Contains("secret"), "Concurrent RSS by role");

        Require(CheckVerity(0, () => 1) == "verified" && CheckVerity(95, () => throw new InvalidOperationException()) == "ENOTSUP",
            "Kernel write refusal or unsupported filesystem");
        Reject(() => CheckVerity(0, () => 0), "fs-verity");
        Reject(() => CheckVerity(0, () => 13), "fs-verity");
        if (!OperatingSystem.IsLinux()) return;
        string path = Combine(folder, "measurement.json");
        int RunSample(string command) => Run(folder, [typeof(Qualification).Assembly.Location, "--measure", path, "/bin/bash", "-c", command],
            executable: Dotnet, success: null).Status;
        Require(RunSample("exit 37") == 37 && !Path.Exists(path), "Failed child published a measurement");
        Require(RunSample("""/bin/bash -c 'printf -v buffer "%8388608s" ""; sleep 0.6; :' & wait $!""") == 0, "Live sample failed");
        var measurement = Read(path);
        var live = measurement[2]!;
        Require((double)measurement[0]! > 0 && (long)measurement[1]! > 0 && (int)live["processesAtPeak"]! >= 2 &&
            (long)live["peakSummedRssBytes"]! > 8388608 &&
            live["bytesByRoleAtPeak"]!.AsObject().Sum(pair => (long)pair.Value!) == (long)live["peakSummedRssBytes"]!, "Live descendant RSS");
        string control = Combine(folder, "immutable");
        string result = Immutable(control);
        Require(File.ReadAllText(control) == "original", "Damaged immutable probe");
        Print(new { measurement, immutableControl = result });
    }

    private static void TestSynthetic(string folder)
    {
        string root = Combine(folder, "chain");
        Reject(() => SyntheticFixture(root, 1), "at least two");
        SyntheticFixture(root, 4);
        Reject(() => SyntheticFixture(root, 4), "new directory");
        var contract = Read(Combine(root, "contract.json"));
        Require((string?)contract["Entry"] == "P3/P3.csproj" && (string?)contract["SdkVersion"] == "10.0.405" &&
            (string?)Read(Combine(root, "global.json"))["sdk"]!["version"] == "10.0.405" &&
            contract["Projects"]!.AsObject().Count == 4 &&
            contract["Projects"]!["P0/P0.csproj"]!["Inputs"]!.Deserialize<string[]>()!.Contains("P0/Message.txt"),
            "Synthetic edit fixture");

        var order = new List<string>();
        bool mismatch = false;
        var driver = new Qualification
        {
            simulate = start =>
            {
                string workspace = start.ArgumentList[1];
                order.Add(GetFileName(start.ArgumentList[0]));
                Require(!File.Exists(Combine(workspace, "graph.generated.json")), "Stale declarations");
                File.WriteAllText(Combine(workspace, "graph.generated.json"), "{}");
                File.WriteAllText(Combine(workspace, "graph.generated.bzl"), mismatch ? order[^1] : "same");
                return new Result(0, "");
            }
        };
        void Pairs(string name) => driver.CompareRunners(new(["--baseline-runner", "a", "--candidate-runner", "b",
            "--samples", "2", "--width", "2", "--depth", "1", Combine(folder, name)]));
        Pairs("equal");
        Require(order is ["a", "b", "b", "a"], "Paired runner order");
        mismatch = true;
        Reject(() => Pairs("mismatch"), "declarations differ");
    }

    private void TestIncrementalLayouts(string folder)
    {
        foreach (string layout in new[] { "nested", "flat" })
        {
            string prefix = IncrementalPrefix(layout), root = Combine(folder, layout);
            Generate(root, [2, 2], 0, Rules, incrementalPrefix: prefix);
            string[] projects = [.. Groups([2, 2], prefix).Values.SelectMany(p => p)];
            Require(projects.Length == 7 && projects.All(p => File.Exists(Combine(root, p))) &&
                Directory.GetDirectories(root).Length == (layout == "nested" ? 1 : 7), "Incremental project layout");
            Require(File.Exists(Combine(root, "global.json")) && File.Exists(Combine(root, "MODULE.bazel")) &&
                !File.Exists(Combine(root, "contract.json")), "Incremental root metadata");
            foreach (string project in projects)
            {
                var document = System.Xml.Linq.XDocument.Load(Combine(root, project));
                Require(document.Descendants("ProjectReference").All(reference => File.Exists(
                    GetFullPath(reference.Attribute("Include")!.Value, GetDirectoryName(Combine(root, project))!))),
                    "Incremental project reference");
            }
            Require(File.Exists(Combine(root, prefix + "Leaf1/Payload.bin")), "Incremental payload path");
            Write(Combine(root, "mappings.json"), Mappings(true, null));
            string inventory = Combine(folder, layout + ".inventory.json");
            Write(inventory, new { projects = new[] { prefix + Entry }, lockFiles = projects.Select(p => GetDirectoryName(p) + "/packages.lock.json") });
            var locked = new Qualification
            {
                simulate = start =>
                {
                    Require(start.FileName == Dotnet && start.WorkingDirectory == root &&
                        start.ArgumentList.Take(2).SequenceEqual(["restore", prefix + Entry]) &&
                        start.ArgumentList.Contains(Combine(root, ".cache/packages")), "Incremental Restore paths");
                    foreach (string project in projects)
                    {
                        string directory = GetDirectoryName(Combine(root, project))!;
                        File.WriteAllText(Combine(directory, "packages.lock.json"), "{}");
                        Directory.CreateDirectory(Combine(directory, "obj"));
                    }
                    return new Result(0, "");
                }
            };
            locked.LockFanout(root, folder, inventory, prefix);
            Require(Digest(Combine(root, "nuget.lock.json")) == Digest(inventory) &&
                projects.All(p => !Directory.Exists(Combine(root, GetDirectoryName(p)!, "obj"))) &&
                File.Exists(Combine(root, prefix + "Entry/Program.cs")), "Incremental locked workspace");
            WholeIncrementalGraph(root, true, prefix);
            string whole = File.ReadAllText(Combine(root, "BUILD.bazel"));
            Require(whole.Contains($"projects=[\"{prefix + Entry}\"]") &&
                whole.Contains($"\"{prefix}*/packages.lock.json\"") && whole.Contains("\"global.json\""), "Incremental whole sources");
            var (targets, branch) = IncrementalGroups(root, [2, 2], true, prefix);
            string grouped = File.ReadAllText(Combine(root, "BUILD.bazel"));
            Require(targets.Contains("//:leaf1_build") && branch == "branch0_build" &&
                grouped.Contains($"projects=[\"{prefix}Leaf1/Leaf1.csproj\"]") &&
                grouped.Contains($"project=\"{prefix + Entry}\"") &&
                grouped.Contains($"\"{prefix}Leaf1/packages.lock.json\""), "Incremental grouped sources");
            Require(!grouped.Contains("output_layouts="), "Default incremental layouts changed");
            IncrementalGroups(root, [2, 2], true, prefix, entryLayoutOnly: true);
            string selected = File.ReadAllText(Combine(root, "BUILD.bazel"));
            Require(selected.Contains($"output_layouts=[\"{prefix + Entry}\"]") &&
                selected.Split("output_layouts=[]").Length - 1 == targets.Length - 2,
                "Incremental entry-only layouts");
            string entryBin = prefix + EntryBin;
            Write(Combine(root, "seed.outputs.json"), new Dictionary<string, object>
            {
                [entryBin + "Entry.dll"] = new { sha256 = "app", mode = 420 },
                [prefix + "Leaf0/bin/Release/net11.0/Leaf0.dll"] = new { sha256 = "leaf", mode = 420 }
            });
            var snapshot = JsonNode.Parse("""{"Entry.dll":{"sha256":"app","mode":420}}""")!.AsObject();
            MatchEntryLayout(root, "seed", snapshot, entryBin);
            snapshot["Entry.dll"]!["sha256"] = "changed";
            Reject(() => MatchEntryLayout(root, "seed", snapshot, entryBin), "Grouped Entry layout differs");
            Write(Combine(root, "seed.summary.json"), new { projects = 7, workspaceLayout = layout });
            CheckIncrementalComparison(root, 7, layout);
            Reject(() => CheckIncrementalComparison(root, 8, layout), "same project count");
            Reject(() => CheckIncrementalComparison(root, 7, layout == "nested" ? "flat" : "nested"), "same workspace layout");
        }
        string legacy = Combine(folder, "flat"), untouched = Combine(folder, "untouched");
        Write(Combine(legacy, "seed.summary.json"), new { projects = 7 });
        CheckIncrementalComparison(legacy, 7, "flat");
        if (!OperatingSystem.IsWindows())
        {
            Reject(() => Incremental(new Options(["--entry-layout-only", untouched])), "with --grouped");
            Reject(() => Incremental(new Options(["--projects", "7", "--grouped", "--compare", legacy, untouched])), "same workspace layout");
            Require(!Directory.Exists(untouched), "Comparison rejected after creating workspace");
        }
    }

    private void TestProducer(string folder)
    {
        string seed = Directory.CreateDirectory(Combine(folder, "seed")).FullName;
        string root = Directory.CreateDirectory(Combine(folder, "consumer")).FullName;
        var receipt = new JsonObject { ["platform"] = "linux-arm64", ["sourceRevision"] = Revision };
        foreach (string file in ProducerFiles) File.WriteAllText(Combine(seed, file), "");
        Write(Combine(seed, "acquisition.json"), receipt);
        File.WriteAllText(Combine(seed, "MODULE.bazel"), $"local_path_override(module_name=\"rules_msbuild\",path={Literal(Rules)})\nregister_toolchains(\"//:produced_managed_registered\")\n");
        File.WriteAllText(Combine(seed, "MODULE.bazel.lock"), "seed");
        File.WriteAllText(Combine(seed, "BUILD.bazel"), "load(\":sdk_declarations.bzl\", \"sdk_targets\")\nsdk_targets(sdk_version=\"11.0.101\",runtime_version=\"11.0.1\",layout={},managed_only=True)\n");
        File.Copy(Combine(Rules, "tests/source_sdk/sdk_declarations.bzl"), Combine(seed, "sdk_declarations.bzl"));
        Directory.CreateDirectory(Combine(seed, "bazel-bin"));
        File.WriteAllText(Combine(root, "BUILD.bazel"), "app_graph(name=\"grouped\")\n");
        Require(JsonNode.DeepEquals(SourceSdk(root, seed), receipt), "Producer receipt");
        string build = File.ReadAllText(Combine(root, "BUILD.bazel"));
        Run(root, ["-c", "import ast; ast.parse(open('BUILD.bazel').read())"], executable: Python);
        Require(build.Contains("sdk_targets(sdk_version=") && build.Contains("managed_only=True") && build.Contains("app_graph(name=\"grouped\")")
            && File.ReadAllText(Combine(root, "MODULE.bazel")).Contains("produced_managed_registered"), "Producer declarations");
        File.WriteAllText(Combine(root, "MODULE.bazel.lock"), "consumer");
        Require(!Directory.Exists(Combine(root, "bazel-bin")) && File.ReadAllText(Combine(seed, "MODULE.bazel.lock")) == "seed", "Inherited producer state");
        Require(ProducerFiles.All(file => Resolved(Combine(root, file)) == Combine(seed, file)), "Copied producer input");
        var macro = Combine(root, "sdk_declarations.bzl");
        Require(Digest(macro) == Digest(Combine(seed, "sdk_declarations.bzl")), "Producer macros");
    }
}
