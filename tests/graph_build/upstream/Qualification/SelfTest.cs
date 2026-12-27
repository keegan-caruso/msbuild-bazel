using System.IO.Compression;

internal static partial class Program
{
    static void Rejected(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid fixture was accepted");
    }

    static void SelfTest(Options options)
    {
        options.Arguments(0);
        var temp = Directory.CreateTempSubdirectory("qualification ");
        try
        {
            TestProduct(temp.FullName);
            TestTrials(temp.FullName);
            TestOutputs(temp.FullName);
            TestBenchmark(temp.FullName);
            TestPreparation();
            TestHttpRecovery(temp.FullName);
            Console.WriteLine("PASS: runtime qualification controls");
        }
        finally { temp.Delete(true); }
    }

    static void TestProduct(string temp)
    {
        var root = Combine(temp, "producer");
        var target = Combine(temp, "consumer");
        var sync = Combine(temp, "sync");
        foreach (var file in SyncFiles.Concat(ProductFiles).Concat(["Code.cs", "app/Code.cs", "native/Task.cs",
            "bazel-bin/output.dll", "app/bin/App.dll", "native/obj/Task.dll"]))
        {
            var path = Combine(root, file);
            Directory.CreateDirectory(GetDirectoryName(path)!);
            File.WriteAllText(path, file);
        }
        File.WriteAllText(Combine(root, "MODULE.bazel"),
            "local_path_override(module_name=\"rules_msbuild\",path=\"/producer/rules\")\n" +
            "runtime_source(urls=[\"file:///producer/source.tar.gz\", \"https://example.invalid/source.tar.gz\"])");
        foreach (var (file, source) in new[] { (GraphContract, "Code.cs"), ("app/contract.json", "Code.cs"), ("native/driver-contract.json", "Task.cs") })
            Write(Combine(root, file), new { SharedInputs = Array.Empty<string>(), Projects = new { Project = new { Inputs = new[] { source } } } });
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Combine(root, "native/coreclr.sh"), (UnixFileMode)493);
        Publish(root, target, DeclaredInputs(root));
        var module = File.ReadAllText(Combine(target, "MODULE.bazel"));
        Require(!module.Contains("/producer/") && module.Contains("https://example.invalid/source.tar.gz"), "Module relocation");
        Require(!Directory.Exists(Combine(target, "app/bin")) && !Directory.Exists(Combine(target, "bazel-bin")), "Unexpected output");

        var query = SyncQuery(root, Combine(temp, "query"));
        Require(query.ArgumentList.Contains("--batch") && query.ArgumentList.Contains("labels(srcs, //:sync)") &&
            query.WorkingDirectory == root && query.Environment["USE_BAZEL_VERSION"] ==
                (Env("USE_BAZEL_VERSION") ?? File.ReadAllText(Combine(Repo, ".bazelversion")).Trim()), "Sync query");
        Publish(root, sync, SyncInputs("//:Code.cs\n@@_main//:native/coreclr.sh\n"));
        Require(!Directory.Exists(Combine(sync, "app")) && !File.Exists(Combine(sync, "runtime-product.json")), "Unexpected product inputs");
        foreach (var dir in new[] { target, sync })
        {
            Require(File.Exists(Combine(dir, "MODULE.bazel.lock")) && File.ReadAllText(Combine(dir, "Code.cs")) == "Code.cs" &&
                !Directory.Exists(Combine(dir, "native/obj")), "Closure inputs");
            if (!OperatingSystem.IsWindows()) Require((int)File.GetUnixFileMode(Combine(dir, "native/coreclr.sh")) == 493, "File mode");
        }
        foreach (var labels in new[] { "", "@other//:Code.cs", "//other:Code.cs", "//:../Code.cs", "//:/Code.cs" })
            Rejected(() => Publish(root, Combine(temp, "invalid"), SyncInputs(labels)));
        if (!OperatingSystem.IsWindows())
        {
            File.Delete(Combine(root, "Code.cs"));
            File.CreateSymbolicLink(Combine(root, "Code.cs"), "app/Code.cs");
            Rejected(() => Publish(root, Combine(temp, "invalid"), DeclaredInputs(root)));
        }
    }

    static void TestTrials(string temp)
    {
        foreach (var flag in new[] { "--oracle", "--qualification-mappings", "--expected-mappings-sha256" })
            Require(Commands["source-trials"].Usage.Contains(flag), "Missing trial option " + flag);
        if (!OperatingSystem.IsWindows())
        {
            var dir = Directory.CreateDirectory(Combine(temp, "links")).FullName;
            var file = Combine(dir, "source.cs");
            var link = Combine(dir, "retained.cs");
            File.WriteAllText(file, "original");
            File.SetUnixFileMode(file, (UnixFileMode)489);
            File.SetLastAccessTimeUtc(file, DateTime.UnixEpoch.AddSeconds(1600000000));
            File.SetLastWriteTimeUtc(file, DateTime.UnixEpoch.AddSeconds(1600000001));
            File.CreateHardLink(link, file);
            var atime = File.GetLastAccessTimeUtc(file);
            var mtime = File.GetLastWriteTimeUtc(file);
            var saved = new SavedFile(file);
            saved.Edit("edited");
            Require(File.ReadAllText(link) == "original" && File.ReadAllText(file) == "edited" &&
                (int)File.GetUnixFileMode(file) == 489, "Hard link changed");
            saved.Restore();
            Require(File.GetLastAccessTimeUtc(file) == atime && File.GetLastWriteTimeUtc(file) == mtime &&
                (int)File.GetUnixFileMode(file) == 489 && File.ReadAllText(file) == "original" &&
                File.ReadAllText(link) == "original" && Directory.GetFiles(dir).Length == 2, "Input attributes not restored");
        }
        var directDir = Directory.CreateDirectory(Combine(temp, "test.outputs")).FullName;
        var proof = new JsonObject { ["managed"] = 2, ["native"] = 1, ["sdkAbsentExecution"] = true, ["packageVerified"] = true };
        var archive = Combine(temp, "outputs.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            foreach (var file in EvidenceFiles)
            {
                var path = Combine(directDir, file);
                File.WriteAllText(path, file == "runtime.json" ? proof.ToJsonString() : file);
                zip.CreateEntryFromFile(path, "test.outputs/" + file);
            }
        }
        var result = Combine(temp, "proof.json");
        var direct = EvidenceFiles.Select(name => new { name = "test.outputs/" + name, uri = new Uri(Combine(directDir, name)).AbsoluteUri }).ToArray();
        var zipped = new { name = "outputs.zip", uri = new Uri(archive).AbsoluteUri };
        JsonObject[] Event(params object[] outputs) => [JsonSerializer.SerializeToNode(new
        {
            id = new { testResult = new { label = "//:runtime_test" } }, testResult = new { testActionOutput = outputs },
        })!.AsObject()];
        foreach (var records in new[] { Event(direct), Event(zipped) })
        {
            var (actual, logs) = RuntimeProof(records, result);
            Require(JsonNode.DeepEquals(actual, proof) && JsonNode.DeepEquals(Read(result), proof) &&
                logs.Keys.ToHashSet().SetEquals(EvidenceFiles.Skip(1)) && logs.All(e => e.Value == e.Key), "Runtime proof");
        }
        Rejected(() => RuntimeProof(Event([.. direct, direct[0]]), result));
        Rejected(() => RuntimeProof(Event([.. direct, zipped]), result));
        Rejected(() => RuntimeProof(Event([new { direct[0].name, direct[1].uri }, .. direct.Skip(1)]), result));
    }

    static void TestOutputs(string temp)
    {
        var artifact = Combine(temp, "test.graph");
        var workspace = Combine(artifact, "workspace");
        var generated = Combine(temp, Generated);
        const string original = "    msbuild_graph(\n        srcs = [],\n        profile_build = profile_build,\n    )";
        File.WriteAllText(generated, original);
        using (var edit = new GraphEdit(temp, "marker"))
        {
            edit.Mark("seed");
            edit.Profile();
            Require(File.ReadAllText(generated).Contains("profile_build = True") && File.ReadAllText(generated).Contains("\"marker\""), "Graph instrumentation");
        }
        Require(File.ReadAllText(generated) == original && !Path.Exists(Combine(temp, "marker")), "Restore graph");
        var contract = JsonNode.Parse("""
            {"Projects":{"App.csproj":{"Inputs":[],"OutputDirectories":["artifacts/obj/app"],"OutputFiles":["app.dll"]}}}
            """)!.AsObject();
        var obj = Directory.CreateDirectory(Combine(artifact, "intermediates/artifacts/obj/app")).FullName;
        Directory.CreateDirectory(workspace);
        File.WriteAllText(Combine(workspace, "app.dll"), "dll");
        foreach (var name in new[] { "app.pdb", "app.AssemblyReference.cache", "App.csproj.GenerateResource.cache", "app.xml" })
            File.WriteAllText(Combine(obj, name), name);
        Require(Products.Capture(workspace, contract).Count == 2 && Products.Capture(workspace, contract, false).Count == 3, "Output selection");
        Directory.CreateDirectory(Combine(temp, "raw-workspace"));
        Write(Combine(temp, "raw-workspace", GraphContract), contract);
        Write(Combine(temp, "binplace.json"), JsonNode.Parse("""{"App.csproj":{"net10.0":["extra.dll"]}}""")!);
        var files = contract["Projects"]!["App.csproj"]!["OutputFiles"]!.AsArray();
        files.Add("extra.dll");
        Products.Validate(contract, temp);
        files.Add("unknown.dll");
        Rejected(() => Products.Validate(contract, temp));
    }

    static void TestBenchmark(string temp)
    {
        var feed = Directory.CreateDirectory(Combine(temp, ".package-source")).FullName;
        var file = Combine(feed, "example.1.0.0.nupkg");
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(zip.CreateEntry("Example.nuspec").Open());
            writer.Write("<package><metadata><id>Example</id><version>1.0.0</version></metadata></package>");
        }
        ExpandRaw(temp);
        var path = Combine(temp, ".nuget/example/1.0.0");
        Require(ContentHash(file) == Read(Combine(path, ".nupkg.metadata")).Text("contentHash") &&
            ContentHash(file) == File.ReadAllText(Combine(path, GetFileName(file) + ".sha512")), "Raw package hashes");
        Rejected(() => ExpandRaw(temp));
        var summary = JsonNode.Parse("""
            {"actionData":[{"mnemonic":"MSBuildGraph","actionsExecuted":"1"},{"mnemonic":"MSBuildGraphRestore","actionsExecuted":1}]}
            """)!;
        ValidateActions("graph-seed", summary, true, true);
        Rejected(() => ValidateActions("body-0-graph", summary, true, true));
        Rejected(() => ValidateActions("no-op-0-graph", summary, false, true));
        Require(Median([1,2,3,10]) == 2.5 && Median([1,3,7]) == 3, "Median");
        var contract = JsonNode.Parse("""
            {"Properties":{"Configuration":"Debug","TargetFramework":"net10.0"},"EntryProperties":{"App":{"configuration":"Release"}}}
            """)!.AsObject();
        Require(RootProperties(contract, "App").Single() == "-p:configuration=Release", "Entry property precedence");
        var graph = new JsonObject { ["one"] = new JsonObject { ["sha256"] = "a", ["mode"] = 365 } };
        var raw = new JsonObject { ["one"] = new JsonObject { ["sha256"] = "a", ["mode"] = 420 } };
        Require(Differences(graph, raw).Count == 0, "Frozen graph product mode");
        raw["one"]!["sha256"] = "b";
        Require(Differences(graph, raw).Count == 1, "Raw product mismatch");
    }

    static void TestPreparation()
    {
        Options OptionsFor(params string[] args) => new(args, Commands["prepare"].Usage);
        var selection = Selection(OptionsFor("--entry", "App.csproj", "--entry=Another.csproj", "--framework=net10.0"));
        Require(selection.Entries.SequenceEqual(["App.csproj", "Another.csproj"]), "Repeated explicit entries");
        Rejected(() => Selection(OptionsFor("--entry", "App.csproj", "--slice", "pipelines")));
        Rejected(() => Selection(OptionsFor("--also-slice=collections")));
        var all = Selection(OptionsFor("--slice=runtime-suites"));
        Require(all.Entries.SequenceEqual(Read(Combine(Upstream, "runtime_source_host_edit.json")).Strings("entries")) &&
            all.Properties.Count > 0, "Full runtime roots and framework overrides");
        var combined = Selection(OptionsFor("--slice=pipelines", "--also-slice=collections", "--also-slice=filesystem"));
        Require(combined.Entries.Length == 5 && combined.Properties.Count == 1, "Combined reviewed selections");
        Rejected(() => Selection(OptionsFor("--slice=pipelines", "--also-slice=pipelines")));
        Rejected(() => WorkspacePath(Stable + "/../outside"));
        Require(WorkspacePath(Stable + "/artifacts/bin/test.dll") == "artifacts/bin/test.dll", "Raw output prefix");
    }

    static void TestHttpRecovery(string temp)
    {
        var source = CreateDir(temp, "closure");
        var nested = Directory.CreateDirectory(Combine(source, "nested/bazel-authored")).FullName;
        File.WriteAllText(Combine(nested, "Code.cs"), "source");
        File.WriteAllText(Combine(source, "bazel-authored.txt"), "authored");
        if (!OperatingSystem.IsWindows()) File.CreateSymbolicLink(Combine(source, "bazel-bin"), Combine(temp, "missing"));
        var manifest = Tree(source, inputs: true);
        var target = Combine(temp, "closure-copy");
        CopyClosure(source, target, manifest);
        Require(File.ReadAllText(Combine(target, "nested/bazel-authored/Code.cs")) == "source" &&
            File.ReadAllText(Combine(target, "bazel-authored.txt")) == "authored" &&
            new FileInfo(Combine(target, "bazel-bin")).LinkTarget == null, "Root convenience link filtering");
        if (!OperatingSystem.IsWindows())
        {
            var link = Combine(source, "output");
            File.CreateSymbolicLink(link, "bazel-authored.txt");
            Rejected(() => Tree(source, inputs: true));
            File.Delete(link);
        }
        Directory.CreateDirectory(Combine(source, "obj"));
        Rejected(() => Tree(source, inputs: true));

        var producer = Combine(temp, "machine-a");
        var consumer = Combine(temp, "machine-b");
        foreach (var workspace in new[] { producer, consumer })
        {
            var dir = Directory.CreateDirectory(Combine(workspace, ToolRoot, "usr/bin")).FullName;
            var file = Combine(dir, "tool");
            File.WriteAllText(file, "declared package bytes");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, (UnixFileMode)493);
        }
        var unpack = JsonNode.Parse("""
            {"mnemonic":"MSBuildNativeToolchainPackages","targetLabel":"//native:tools","cacheHit":false,
             "runner":"processwrapper-sandbox","actualOutputs":[{"path":"native/tools.root/usr/bin/tool","digest":{"hash":"verified"}}]}
            """)!.AsObject();
        var rows = ProductActions.SelectMany(pair => Enumerable.Range(0, pair.Value).Select(_ => new JsonObject
        {
            ["mnemonic"] = pair.Key, ["cacheHit"] = true, ["runner"] = "remote cache hit",
        })).Append(unpack).ToList();
        var proof = VerifyRecovery(rows, [unpack], producer, consumer);
        Require((int)proof["remoteHits"]! == 8 && proof["localPreparation"]!.Flag("matchesColdBytesModesLinks"), "Recovery proof");
        Rejected(() => VerifyRecovery([.. rows, new JsonObject { ["mnemonic"] = "UnexpectedProducer" }], [unpack], producer, consumer));
        var altered = unpack.DeepClone().AsObject();
        altered["actualOutputs"]![0]!["digest"]!["hash"] = "mismatch";
        Rejected(() => VerifyRecovery(rows, [altered], producer, consumer));
        var tool = Combine(consumer, ToolRoot, "usr/bin/tool");
        if (OperatingSystem.IsWindows()) File.WriteAllText(tool, "corrupt");
        else File.SetUnixFileMode(tool, (UnixFileMode)420);
        Rejected(() => VerifyRecovery(rows, [unpack], producer, consumer));
    }
}
