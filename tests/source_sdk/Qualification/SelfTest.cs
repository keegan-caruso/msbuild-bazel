using System.IO.Compression;

internal sealed partial class Qualification
{
    private static void SelfTest()
    {
        using var temp = new TemporaryDirectory("sdk-qualification-");
        string root = Resolved(temp.FullName);
        TestReadOnlyOutputs(root);
        TestLogs(root);
        TestNativeProbes(root);
        TestNativeMetrics(root);
        TestRuntimeViews(root);
        TestArchives(root);
        TestPreparation(root);
        TestLayouts(root);
        TestRecovery(root);
        TestScenarios(root);
        Console.WriteLine("PASS source SDK qualification controls");
    }

    private static void TestReadOnlyOutputs(string root)
    {
        if (OperatingSystem.IsWindows()) return;
        var external = Directory.CreateDirectory(Combine(root, "outside"));
        var original = external.UnixFileMode;
        external.UnixFileMode &= ~UnixFileMode.UserWrite;
        try
        {
            string path;
            using (var output = new TemporaryDirectory("readonly-"))
            {
                path = output.FullName;
                var tree = Directory.CreateDirectory(Combine(output.Subdirectory("sdk"), "nested"));
                Directory.CreateSymbolicLink(Combine(tree.FullName, "link"), external.FullName);
                File.WriteAllText(Combine(tree.FullName, "file"), "data");
                tree.UnixFileMode &= ~UnixFileMode.UserWrite;
            }
            external.Refresh();
            Require(!Directory.Exists(path) && external.UnixFileMode == (original & ~UnixFileMode.UserWrite),
                "Output cleanup left files or changed the symlink target");
        }
        finally { external.UnixFileMode = original; }
    }

    private static void TestNativeProbes(string root)
    {
        string[] remote = ["--spawn_strategy=remote", "--disk_cache=/cache", "--remote_cache=grpc://worker"];
        foreach (var target in new[] { "jit", "coreclr" })
        {
            var probe = new NativeProbe(target + "_probe", remote);
            var args = probe.Arguments("edit", target + "_edit");
            foreach (var option in remote)
                Require(args.Last(a => a.StartsWith(option.Split('=')[0] + "=")) == option, "Remote override lost: " + option);
            Require(args[^1] == $"//{target}_probe:{target}_edit" && args.Any(a => a.StartsWith("--build_event_json_file=")),
                "Missing object probe target or BEP");
            var worker = new NativeProbe(target + "_probe", ["--remote_executor=grpc://worker", "--remote_download_outputs=minimal"]);
            var flags = worker.Arguments("clean");
            Require(flags.Contains("--spawn_strategy=remote") && flags.Contains("--noremote_accept_cached") &&
                flags.Contains("--noremote_local_fallback") && flags.Last(a => a.StartsWith("--remote_download_outputs=")) == "--remote_download_outputs=toplevel",
                "Unsafe remote object flags");
            string unit = target == "jit" ? "abi.cpp" : "array.cpp";
            string library = target == "jit" ? "libclrjit.so" : "libcoreclr.so";
            JsonObject Row(string kind, string output) => new()
            {
                ["mnemonic"] = "RuntimeNative" + kind, ["runner"] = "remote", ["cacheHit"] = false,
                ["listedOutputs"] = new JsonArray($"bin/{target}_probe/{target}_objects/edit/{output}"),
                ["inputs"] = new JsonArray(new JsonObject { ["path"] = target + "_probe/" + unit }, new JsonObject { ["path"] = "unit.pch.tar" }),
            };
            var compile = Row("Compile", "objects/123-" + unit + ".o");
            var link = Row("Link", library);
            worker.CheckBuild("edit", [compile, link]);
            worker.CheckBuild("revert", [compile, link]);
            Reject(() => worker.CheckBuild("noop", [link]));
            Reject(() => worker.CheckBuild("edit", [compile, Row("Link", "wrong.so")]));
            Reject(() => worker.CheckBuild("edit", [compile, compile, link]));
            Reject(() => worker.CheckBuild("reference_edit", []));
            foreach (var change in new JsonObject[] { new() { ["runner"] = "linux-sandbox" }, new() { ["cacheHit"] = true }, new() { ["exitCode"] = 1 } })
            {
                Reject(() => worker.CheckBuild("edit", [RuntimeMerge(compile, change), link]), "uncached remote execution");
                Reject(() => worker.CheckBuild("revert", [compile, RuntimeMerge(link, change)]), "uncached remote execution");
            }
            var local = new NativeProbe(target + "_probe", []);
            Require(local.Arguments("clean").Contains("--spawn_strategy=sandboxed"), "Lost local object defaults");
            local.CheckBuild("edit", [RuntimeMerge(compile, new() { ["runner"] = "linux-sandbox" }), RuntimeMerge(link, new() { ["runner"] = "linux-sandbox" })]);
        }
        Reject(() => NativeProbe.Declare("@invalid"));
        string archive = Combine(root, "source.tar");
        using (var writer = new System.Formats.Tar.TarWriter(File.Create(archive)))
            AddText(writer, "src/runtime/src/native/libs/System.Native/pal_time.c", "return minipal_lowres_ticks();");
        var (original, edited) = NativeProbe.PalTimeInputs(archive);
        Require(original.AsSpan().SequenceEqual("return minipal_lowres_ticks();"u8) &&
            edited.AsSpan().SequenceEqual("return minipal_lowres_ticks() + 1;"u8), "Unexpected System.Native edit");
    }

    private static void TestLogs(string root)
    {
        var log = Combine(root, "execution.json");
        const string hit = """{"mnemonic":"SourceSdkBuild","cacheHit":true}""";
        const string miss = """{"mnemonic":"SourceSdkBuild","cacheHit":false}""";
        File.WriteAllText(log, hit);
        CheckDirect(log, true);
        File.WriteAllText(log, miss);
        CheckDirect(log, false);
        foreach (var rows in new[] { "", miss, hit + hit, hit + """{"mnemonic":"SourceSdkArchive"}""", hit + """{"mnemonic":"SourceSdkLayout"}""" })
        {
            File.WriteAllText(log, rows);
            Reject(() => CheckDirect(log, true), "direct SDK");
        }

        var stages = new[] { "SourceSdkComponentRuntime", "SourceSdkComponentCompiler", "SourceSdkComponentFsharp", "SourceSdkComponentAspnetcore", "SourceSdkAssemble" };
        var split = stages.Select(name => hit.Replace("SourceSdkBuild", name)).ToArray();
        File.WriteAllText(log, string.Concat(split));
        CheckDirect(log, true, split: true);
        Reject(() => CheckDirect(log, true), "direct SDK");
        foreach (var stage in split)
        {
            foreach (var replacement in new[] { "", hit, stage + stage, stage.Replace("true", "false") })
            {
                File.WriteAllText(log, string.Concat(split).Replace(stage, replacement));
                Reject(() => CheckDirect(log, true, split: true), "direct SDK");
            }
        }

        File.WriteAllText(log, """
            {"mnemonic":"TestRunner","commandArgs":["/test-setup.sh"],"metrics":{"executionWallTime":"0.076s"},"inputs":[
              {"path":"bin/smoke.runfiles/main/a/shared/Microsoft.NETCore.App/11.0.1/core","digest":{"sizeBytes":"42"}},
              {"path":"bin/smoke.runfiles/main/b/shared/Microsoft.NETCore.App/11.0.1/core","digest":{"sizeBytes":"42"}},
              {"path":"bin/other.runfiles/ignored","digest":{"sizeBytes":"100"}}]}
            {"mnemonic":"TestRunner","commandArgs":["/xml.sh"],"metrics":{"executionWallTime":"10s"},"inputs":[{"path":"bin/smoke.runfiles/ignored"}]}
            {"mnemonic":"TestRunner","cacheHit":true,"commandArgs":["/test-setup.sh"],"metrics":{"executionWallTime":"10s"}}
            """);
        Require(Actions(log).All(x => x.metrics == null), "Unexpected details");
        Dictionary<string, Input> files = [];
        var actions = Actions(log, files);
        Require(actions[1].metrics == null && ExecutionSeconds(actions) == .076, "Counted cached or XML actions");
        actions[0] = actions[0] with { metrics = null };
        Require(ExecutionSeconds(actions) == null, "Unavailable timing");
        var inventory = JsonSerializer.SerializeToNode(Inventory(Combine(root, "files.json"), files, null))!;
        Require((long)inventory["logicalBytes"]! == 84 && inventory["frameworkLayouts"]!.AsObject().Count == 2 && files.Count == 2, "Runfiles inventory");
        Reject(() => Inventory(Combine(root, "invalid.json"), files, "11.0.1"), "one runtime layout");

        File.WriteAllText(log, """
            {"traceEvents":[
              {"name":"stage remote inputs","cat":"remote output download","ph":"X","dur":2000000,"tid":1,"ts":100},
              {"name":"stage remote inputs","cat":"remote output download","ph":"X","dur":3000000,"tid":2,"ts":100},
              {"name":"stage remote inputs","cat":"other","ph":"X","dur":100000000},
              {"ph":"X","dur":4000000,"tid":1,"ts":0,"args":{"mnemonic":"TestRunner","target":"//:smoke"}}]}
            """);
        var profile = JsonSerializer.SerializeToNode(Profile(log))!;
        Require((double)profile["remoteInputStagingSpanSeconds"]! == 5 && (double)profile["testRemoteInputStagingSpanSeconds"]! == 2, "Wrong staging lane");
        File.WriteAllText(log, "[]");
        profile = JsonSerializer.SerializeToNode(Profile(log))!;
        Require(profile["remoteInputStagingSpanSeconds"] == null && profile["testRemoteInputStagingSpanSeconds"] == null, "Empty staging spans");
    }

    private static string Argument(ProcessStartInfo start, string key) =>
        start.ArgumentList.Single(x => x.StartsWith(key + "=", StringComparison.Ordinal))[(key.Length + 1)..];

    private static void TestRecovery(string root)
    {
        var seed = Combine(root, "seed");
        var producer = Combine(root, "producer");
        var output = Combine(producer, "execroot/main/bazel-out");
        const string archive = "oracle/archive.generated/sdk.tar.gz";
        Directory.CreateDirectory(seed);
        Directory.CreateDirectory(GetDirectoryName(Combine(output, archive))!);
        Directory.CreateSymbolicLink(Combine(seed, "bazel-out"), output);
        File.WriteAllText(Combine(output, archive), "produced SDK");
        File.WriteAllText(Combine(seed, "App.cs"), "original");
        File.WriteAllText(Combine(seed, "BUILD.bazel"), "declarations");
        File.WriteAllText(Combine(seed, "MODULE.bazel.lock"), "{}");
        const string producerError = "cached SDK producer and archive";
        foreach (var (mode, error) in new (string, string?)[]
        {
            ("full", null), ("locked", null), ("smoke", null), ("wrong", "digest differs"),
            ("cached", "fresh test"), ("missing", "cached smoke graph"),
            ("no-build", producerError), ("no-archive", producerError), ("archive-miss", producerError)
        })
        {
            var folder = Combine(root, mode);
            var workspace = Combine(folder, "workspace");
            bool smoke = mode != "full";
            const string sdk = "11.0.101";
            Write(Combine(seed, "app-contract.json"), new { SdkVersion = sdk });
            int calls = 0;
            Result Simulate(ProcessStartInfo start)
            {
                calls++;
                Require(start.FileName == Bazel && start.Environment["USE_BAZEL_VERSION"] ==
                    Env("USE_BAZEL_VERSION", File.ReadAllText(Combine(Rules, ".bazelversion")).Trim()), "Bazel selector");
                if (start.ArgumentList.Contains("shutdown"))
                {
                    Require(calls == 1 && start.WorkingDirectory == seed, "Shutdown order");
                    return new(0, "");
                }
                string log = Argument(start, "--execution_log_json_file");
                bool edit = GetFileName(log) != "recover.execution.json";
                Require(start.WorkingDirectory == workspace && start.ArgumentList.Contains("--nocache_test_results") == (smoke || edit), "Test caching");
                Require(Argument(start, "--remote_download_outputs") == (smoke ? "toplevel" : "all"), "Downloads");
                if (smoke) Require(Argument(start, "--remote_max_connections") == "1", "Connections");
                var hash = mode == "wrong" ? "wrong" : Digest(Combine(output, archive));
                File.WriteAllText(log, mode == "no-build" ? "" : JsonSerializer.Serialize(new { mnemonic = "SourceSdkBuild", cacheHit = true }));
                if (mode != "no-archive")
                    File.AppendAllText(log, JsonSerializer.Serialize(new { mnemonic = "SourceSdkArchive", cacheHit = mode != "archive-miss",
                        actualOutputs = new[] { new { path = archive, digest = new { hash } } } }));
                if (mode != "missing") File.AppendAllText(log, JsonSerializer.Serialize(new { mnemonic = "MSBuildGraph", cacheHit = !edit }));
                if (smoke || edit) File.AppendAllText(log, JsonSerializer.Serialize(new { mnemonic = "TestRunner", cacheHit = mode == "cached",
                    commandArgs = new[] { "/test-setup.sh" }, metrics = new { executionWallTime = "0.076s" },
                    inputs = new[] { new { path = "bin/smoke.runfiles/main/runtime/shared/Microsoft.NETCore.App/11.0.1/core", digest = new { sizeBytes = "42" } } } }));
                Require(start.ArgumentList.Contains("--generate_json_trace_profile") && start.ArgumentList.Contains("--noslim_profile")
                    && start.ArgumentList.Contains("--experimental_profile_include_target_label"), "Trace arguments");
                File.WriteAllText(Argument(start, "--profile"), "[]");
                if (mode == "locked") Require(Argument(start, "--lockfile_mode") == "error" &&
                    File.ReadAllText(Combine(workspace, "MODULE.bazel.lock")) == "{}", "Lockfile");
                if (!smoke)
                {
                    var sdkArchive = Combine(workspace, "bazel-out", archive);
                    Directory.CreateDirectory(GetDirectoryName(sdkArchive)!);
                    File.WriteAllText(sdkArchive, "produced SDK");
                }
                return new(0, "SDK_FROM_SOURCE=" + Runtime(sdk));
            }

            List<string> args = [seed, folder, "--cache=https://fixture.invalid", "--profile"];
            if (smoke) args.AddRange(["--smoke-only", "--remote-connections=1"]);
            if (mode == "locked") args.Add("--locked");
            if (mode == "full") args.Add("--seed-output-base=" + producer);
            void RunTest() => new Qualification { simulate = Simulate }.Recover(new([.. args]));
            if (error != null) Reject(RunTest, error);
            else
            {
                RunTest();
                var report = Read(Combine(folder, "report.json"));
                var runs = report["runs"]!.AsArray();
                Require(calls == (mode == "full" ? 4 : smoke ? 1 : 3) && runs.Count == (smoke ? 1 : 3), "Recovery steps");
                Require((string?)report["runtimeVersion"] == Runtime(sdk) && (string?)report["stoppedProducerOutputBase"] == (mode == "full" ? producer : null), "Seed identity");
                Require(File.Exists((string?)runs[0]!["profile"]!["path"]) && File.Exists((string?)runs[0]!["runfiles"]!["path"]), "Profile files");
                if (smoke) Require((double)runs[0]!["testExecutionSeconds"]! == .076 && (long)runs[0]!["runfiles"]!["logicalBytes"]! == 42, "Smoke metrics");
                else Require(runs[0]!["testExecutionSeconds"] == null && !(bool)runs[0]!["runfiles"]!["available"]! &&
                    File.ReadAllText(Combine(workspace, "App.cs")).Contains(Runtime(sdk)), "Full recovery report");
            }
            Require(File.ReadAllText(Combine(seed, "App.cs")) == "original" && File.ReadAllText(Combine(seed, "BUILD.bazel")) == "declarations", "Modified seed");
        }
    }

    private static void TestScenarios(string root)
    {
        foreach (var mode in new[] { "legacy", "example", "current", "wrong-host", "SourceSdkBuild", "SourceSdkArchive", "SourceSdkComponentCompiler", "SourceRuntimePack", "SourceSdkAssemble" })
        {
            var folder = Combine(root, "scenario-" + mode);
            var workspace = Combine(folder, "project");
            var sdk = mode == "legacy" ? "10.0.100" : "11.0.101";
            var tfm = "net" + sdk[..sdk.LastIndexOf('.')];
            Directory.CreateDirectory(workspace);
            File.WriteAllText(Combine(workspace, "BUILD.bazel"), "");
            Write(Combine(workspace, "global.json"), new { sdk = new { version = mode == "example" ? sdk : "9.0.100" } });
            if (mode != "example") Write(Combine(workspace, "app-contract.json"), new { SdkVersion = sdk });
            var output = Combine(workspace, "bazel-bin/scenarios");
            var host = Combine(output, "publish_host");
            var version = mode == "example" ? "9.3.2" : "";
            var other = mode == "example" ? "RULES_MSBUILD_BAZEL" : "RULES_MSBUILD_BAZELISK";
            var selector = mode == "example" ? "RULES_MSBUILD_BAZELISK" : "RULES_MSBUILD_BAZEL";
            var before = new[] { selector, other, "USE_BAZEL_VERSION" }.ToDictionary(x => x, Environment.GetEnvironmentVariable);
            int calls = 0;
            bool shutdown = false;
            var fail = mode switch { "SourceSdkBuild" or "SourceSdkArchive" => 1, "SourceSdkAssemble" => 4, "SourceSdkComponentCompiler" or "SourceRuntimePack" => 2, _ => 0 };
            Result Simulate(ProcessStartInfo start)
            {
                if (start.FileName == host)
                {
                    var core = Combine(output, "shared/Microsoft.NETCore.App", Runtime(sdk), "core.dll");
                    Directory.CreateDirectory(GetDirectoryName(core)!);
                    File.WriteAllText(core, "");
                    return new(0, "SOURCE_SDK_PUBLISH\n" + JsonSerializer.Serialize(new { runtimeVersion = Runtime(sdk),
                        processPath = mode == "wrong-host" ? "/bin/sh" : host, coreLibraryPath = core }));
                }
                Require(start.FileName == "/fixture/bazel" && start.WorkingDirectory == workspace &&
                    start.Environment["USE_BAZEL_VERSION"] == (version == "" ? File.ReadAllText(Combine(Rules, ".bazelversion")).Trim() : version), "Bazel override");
                Require(start.ArgumentList.Take(2).SequenceEqual(["--host_jvm_args=-Xmx1024m", "--output_user_root=" + root]) &&
                    start.ArgumentList.Contains("--batch") && Argument(start, "--output_base") == folder, "Startup options");
                if (start.ArgumentList.Contains("shutdown"))
                {
                    shutdown = true;
                    return new(0, "");
                }
                calls++;
                var log = Argument(start, "--execution_log_json_file");
                File.WriteAllText(log, JsonSerializer.Serialize(new { mnemonic = fail == calls ? mode : "MSBuildGraph", cacheHit = false }));
                if (calls <= 3) Require(start.ArgumentList.Contains("--nocache_test_results"), "Test must execute");
                if (calls < 3)
                {
                    var edited = File.ReadAllText(Combine(workspace, "scenarios/PackageApp.cs")).Contains("PackageValue.Get() + 1");
                    return new(0, edited ? "SOURCE_SDK_PACKAGE=43" : "SOURCE_SDK_PACKAGE=42");
                }
                if (calls == 3) return new(0, "<p>source SDK razor</p>");
                Require(start.ArgumentList.Contains("//scenarios:publish_host") && start.ArgumentList.Contains("//scenarios:pack"), "Publish targets");
                Directory.CreateDirectory(Combine(output, "pack"));
                File.WriteAllText(host, "");
                using var archive = ZipFile.Open(Combine(output, "pack/SourceSdk.Package.1.0.0.nupkg"), ZipArchiveMode.Create);
                using (var spec = new StreamWriter(archive.CreateEntry("package.nuspec").Open()))
                    spec.Write("<package><metadata><id>SourceSdk.Package</id><version>1.0.0</version></metadata></package>");
                using var dll = archive.CreateEntry($"lib/{tfm}/Package.dll").Open();
                dll.Write("MZfixture"u8);
                return new(0, "");
            }
            try
            {
                Environment.SetEnvironmentVariable(selector, "/fixture/bazel");
                Environment.SetEnvironmentVariable(other, null);
                Environment.SetEnvironmentVariable("USE_BAZEL_VERSION", version);
                void RunTest() => new Qualification { simulate = Simulate }.Scenarios(new([folder, "--workspace=" + workspace,
                    "--output-base=" + folder, "--batch", "--bazel-startup-option=--host_jvm_args=-Xmx1024m",
                    "--bazel-startup-option=--output_user_root=" + root, "--require-source-reuse"]));
                if (fail != 0) Reject(RunTest, "rebuilt " + mode);
                else if (mode == "wrong-host") Reject(RunTest, "processPath");
                else
                {
                    RunTest();
                    Require((string?)Read(Combine(workspace, "scenarios/publish.json"))["SdkVersion"] == sdk &&
                        File.ReadAllText(Combine(workspace, "scenarios/Publish.csproj")).Contains(tfm) &&
                        File.ReadAllText(Combine(workspace, "scenarios/BUILD.bazel")).Contains(tfm), "SDK version substitution");
                    Require((string?)Read(Combine(folder, "scenarios-report.json")).AsArray().Last()!["output"] == "SOURCE_SDK_PUBLISH", "Published app");
                }
                Require(shutdown && calls == (fail == 0 ? 4 : fail), "Shutdown or early exit");
            }
            finally
            {
                foreach (var (name, value) in before) Environment.SetEnvironmentVariable(name, value);
            }
        }
    }
}
