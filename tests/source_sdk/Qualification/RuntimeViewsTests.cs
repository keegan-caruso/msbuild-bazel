internal sealed partial class Qualification
{
    private const string RuntimeCore = "app.runfiles/view_core_layout/shared/Microsoft.NETCore.App/System.Runtime.dll";
    private const string RuntimeWeb = "app.runfiles/view_aspnetcore_layout/shared/Microsoft.AspNetCore.App/Html.dll";
    private const string RuntimeNative = "app.runfiles/native_probe/view_libSystem.Native.so/libSystem.Native.so";
    private static readonly Dictionary<string, string[]> RuntimeRunfiles = new()
    {
        ["core"] = [RuntimeCore], ["web"] = [RuntimeCore, RuntimeWeb], ["stable"] = ["app.runfiles/host/dotnet"],
        ["native_test"] = [RuntimeNative], ["control"] = ["app.runfiles/native_probe/view_libclrjit.so/libclrjit.so"],
    };

    private static JsonObject RuntimeMerge(JsonObject row, JsonObject changes)
    {
        var result = (JsonObject)row.DeepClone();
        foreach (var (name, value) in changes) result[name] = value?.DeepClone();
        return result;
    }

    private static List<JsonObject> RuntimeTrace(string phase, string runner)
    {
        bool edited = phase == "edit";
        List<string> kinds = ["SourceRuntimeFramework", "SourceRuntimeFramework"];
        kinds.AddRange(edited ? ["RuntimeNativeCompile", "RuntimeNativeCompile", "RuntimeNativeLink", "RuntimeNativeArchive"] : ["MSBuildGraph", "SourceRuntimeParts"]);
        JsonObject Fields(string kind, string label, string[] paths) => new()
        {
            ["runner"] = runner, ["cacheHit"] = phase == "recover", ["mnemonic"] = kind, ["targetLabel"] = "//native_probe:" + label,
            ["inputs"] = new JsonArray(paths.Select(path => (JsonNode)new JsonObject { ["path"] = path }).ToArray()),
        };
        return [.. kinds.Select(kind => Fields(kind, "graph", ["sdk/packs/Microsoft.NETCore.App.Ref/ref/net11.0/System.Runtime.dll"])),
            .. (edited ? RuntimeAffected : RuntimeTests).Select(name => Fields("TestRunner", name, RuntimeRunfiles[name]))];
    }

    internal static void TestRuntimeViews(string root)
    {
        foreach (var (name, paths) in new (string, string[])[]
        {
            ("control", [RuntimeNative]), ("stable", [RuntimeNative]), ("native_test", []),
            ("core", [RuntimeCore, RuntimeWeb]), ("web", [RuntimeCore]), ("core", [RuntimeCore, "a/sdk/targets"]),
        }) Reject(() => RuntimeCheckInputs(name, paths));

        foreach (var (phase, count) in new[] { ("clean", 6), ("edit", 1), ("recover", 6) })
        {
            var rows = RuntimeTrace(phase, phase == "recover" ? "remote cache hit" : "remote");
            var strip = RuntimeMerge(rows[0], new() { ["mnemonic"] = "SourceSdkStripRuntime" });
            var stripped = rows.Concat(Enumerable.Repeat(strip, count)).ToArray();
            RuntimeCheckSpawns(stripped, phase, true, stripped: true, verbose: false);
            foreach (var invalid in new IEnumerable<JsonObject>[]
            {
                rows, stripped.Append(strip), stripped.Append(RuntimeMerge(strip, new() { ["mnemonic"] = "SourceSdkRuntimeSymbols" })),
            }) Reject(() => RuntimeCheckSpawns(invalid, phase, true, stripped: true, verbose: false));
            Reject(() => RuntimeCheckSpawns(stripped, phase, true, verbose: false));
        }
        Reject(() => RuntimeCheckInputs("core", [RuntimeCore, "app.runfiles/libSystem.Native.so.dbg"]), "debugger");

        var remoteOptions = new RuntimeOptions("seed", "producer", "grpc://cache", Executor: "grpc://worker", Jobs: 4, LockfileMode: "update");
        var flags = RuntimeFlags(remoteOptions, "edit");
        Require(new[] { "--jobs=4", "--lockfile_mode=update", "--spawn_strategy=remote", "--remote_executor=grpc://worker",
            "--noremote_local_fallback", "--noremote_accept_cached" }.All(flags.Contains), "Remote execution flags");
        Require(!flags.Any(flag => flag.StartsWith("--remote_download_regex=", StringComparison.Ordinal)), "Unexpected download regex");
        remoteOptions = remoteOptions with { RemoteDownloadRegex = ".*/baseline/.*" };
        foreach (string phase in new[] { "sources", "clean", "noop", "edit", "missing" })
            Require(RuntimeFlags(remoteOptions, phase).Contains("--remote_download_regex=.*/baseline/.*"), "Missing download regex for " + phase);
        var clean = RuntimeTrace("clean", "remote");
        RuntimeCheckSpawns(clean, "clean", remote: true);
        foreach (string runner in new[] { "linux-sandbox", "local", "remote cache hit" })
        {
            clean[^1]["runner"] = runner;
            Reject(() => RuntimeCheckSpawns(clean, "clean", remote: true));
        }

        var recovery = new RuntimeOptions("recover", "producer", "grpc://cache");
        flags = RuntimeFlags(recovery, "recover");
        Require(new[] { "--experimental_remote_require_cached", "--noremote_upload_local_results", "--remote_executor=", "--disk_cache=",
            "--noremote_local_fallback", "--experimental_build_event_upload_strategy=local" }.All(flags.Contains), "Read-only recovery flags");
        var recovered = RuntimeTrace("recover", "remote cache hit");
        RuntimeCheckSpawns(recovered, "recover", remote: false);
        foreach (var change in new JsonObject[] { new() { ["cacheHit"] = false }, new() { ["runner"] = "remote" },
            new() { ["runner"] = "linux-sandbox" }, new() { ["exitCode"] = 1 } })
            Reject(() => RuntimeCheckSpawns([RuntimeMerge(recovered[0], change), .. recovered.Skip(1)], "recover", remote: false));
        Reject(() => RuntimeCheckSpawns(recovered.SkipLast(1), "recover", remote: false));

        var edited = RuntimeTrace("edit", "linux-sandbox");
        RuntimeCheckSpawns(edited, "edit", remote: false);
        RuntimeCheckSpawns([], "noop", remote: false);
        foreach (string kind in new[] { "SourceRuntimeLayout", "SourceSdkNativeEdit", "SourceRuntimeLibrary", "SourceRuntimeParts", "MSBuildGraph",
            "RuntimeNativeCompile", "RuntimeNative", "SourceSdkBuild", "TestRunner" })
        {
            var extra = RuntimeMerge(edited[0], new() { ["mnemonic"] = kind, ["targetLabel"] = "//native_probe:control",
                ["inputs"] = new JsonArray(new JsonObject { ["path"] = RuntimeRunfiles["control"][0] }) });
            Reject(() => RuntimeCheckSpawns(edited.Append(extra), "edit", remote: false));
        }
        Reject(() => RuntimeCheckSpawns(edited.Skip(1), "edit", remote: false));
        var core = edited.Single(row => (string?)row["targetLabel"] == "//native_probe:core");
        Reject(() => RuntimeCheckSpawns(edited.Append(core), "edit", remote: false));
        Reject(() => RuntimeCheckSpawns(edited, "noop", remote: false));

        var parsed = RuntimeArguments(["seed", "producer", "--cache=grpc://cache", "--strip-runtime", "--jobs", "3", "--lockfile_mode=error"]);
        Require(parsed.StripRuntime && parsed.Jobs == 3 && parsed.LockfileMode == "error", "Runtime CLI aliases and strip selection");
        foreach (var invalid in new string[][]
        {
            ["seed", "producer"], ["seed", "producer", "--cache=x", "--jobs=0"],
            ["recover", "producer", "--cache=x", "--executor=x"], ["seed", "producer", "--cache=x", "--remote-download-regex=x"],
        })
        {
            bool rejected = false;
            try { RuntimeArguments(invalid); } catch (ArgumentException) { rejected = true; }
            Require(rejected, "Invalid runtime CLI accepted");
        }
        RuntimeRunnerTests(root);

    }

    private static void RuntimeRunnerTests(string root)
    {
        string workspace = Combine(root, "runtime-command");
        Directory.CreateDirectory(Combine(workspace, "native_probe/evidence"));
        string previous = Environment.CurrentDirectory;
        string? bazelisk = Env("RULES_MSBUILD_BAZELISK"), version = Env("USE_BAZEL_VERSION");
        try
        {
            Environment.CurrentDirectory = workspace;
            Environment.SetEnvironmentVariable("USE_BAZEL_VERSION", "fixture-version");
            foreach (string phase in new[] { "sources", "noop", "missing" })
            {
                Result Simulate(ProcessStartInfo start)
                {
                    var args = start.ArgumentList;
                    Require(start.FileName == Env("RULES_MSBUILD_BAZELISK", "bazelisk") && start.WorkingDirectory == workspace,
                        "Runtime qualifier process boundary");
                    Require(start.Environment["USE_BAZEL_VERSION"] == "fixture-version", "Runtime qualifier lost caller version");
                    Require(args.Take(5).SequenceEqual(["--batch", "--ignore_all_rc_files", "--host_jvm_args=-Xmx1400m",
                        "--output_base=/fixture/base", phase == "sources" ? "build" : "test"]), "Runtime startup arguments");
                    Require(args.Contains("--extra_toolchains=@stable//:all") && args.Contains("--noremote_accept_cached") &&
                        args.Contains("--spawn_strategy=linux-sandbox") && args.Contains("--test_output=all") == (phase != "sources") &&
                        args.Contains("--local_test_jobs=1") == (phase != "sources"), "Runtime execution flags");
                    string[] targets = phase switch { "sources" => ["reference_sources_clean"], "missing" => ["missing"], _ => ["native_edit", .. RuntimeTests] };
                    Require(args.Where(arg => arg.StartsWith("//", StringComparison.Ordinal)).SequenceEqual(targets.Select(name => "//native_probe:" + name)),
                        "Runtime phase targets");
                    string trace = args.Single(arg => arg.StartsWith("--execution_log_json_file=", StringComparison.Ordinal)).Split('=', 2)[1];
                    JsonObject[] rows = phase switch
                    {
                        "sources" => [new() { ["mnemonic"] = "SourceSdkNativeSources", ["runner"] = "linux-sandbox" }],
                        "missing" => [new() { ["mnemonic"] = "TestRunner", ["runner"] = "linux-sandbox", ["exitCode"] = 1,
                            ["targetLabel"] = "//native_probe:missing", ["inputs"] = new JsonArray() }],
                        _ => [],
                    };
                    NativeWriteRows(trace, rows);
                    return new(phase == "missing" ? 3 : 0, phase == "missing" ? "Missing declared probe.so" : "");
                }
                Require(new Qualification { simulate = Simulate }.RuntimeRun(new("seed", "producer", "grpc://cache"), "/fixture/base", phase) == null,
                    "Non-product runtime phase returned hashes");
            }
            foreach (var result in new[] { new Result(0, "WARNING: Remote Cache: unavailable"), new Result(1, "failed") })
                Reject(() => new Qualification { simulate = _ => result }.RuntimeRun(new("seed", "producer", "grpc://cache"), "/fixture/base", "noop"),
                    "Failed noop");
            Reject(() => new Qualification { simulate = _ => new(0, "Missing declared probe.so") }
                .RuntimeRun(new("seed", "producer", "grpc://cache"), "/fixture/base", "missing"), "did not fail");

            if (OperatingSystem.IsWindows()) return;
            // The child must see both streams in the live log before it can succeed.
            string shim = Combine(workspace, "bazelisk");
            File.WriteAllText(shim, """
                #!/bin/sh
                test -z "$USE_BAZEL_VERSION" || exit 1
                : > native_probe/evidence/noop.json
                log=native_probe/evidence/noop.log
                echo progress
                echo diagnostic >&2
                for i in 1 2 3 4 5; do
                    grep -q progress "$log" && grep -q diagnostic "$log" && exit 0
                    sleep 1
                done
                exit 2
                """);
            File.SetUnixFileMode(shim, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Environment.SetEnvironmentVariable("RULES_MSBUILD_BAZELISK", shim);
            Environment.SetEnvironmentVariable("USE_BAZEL_VERSION", null);
            new Qualification().RuntimeRun(new("seed", "producer", "grpc://cache"), "/fixture/base", "noop");
        }
        finally
        {
            Environment.CurrentDirectory = previous;
            Environment.SetEnvironmentVariable("RULES_MSBUILD_BAZELISK", bazelisk);
            Environment.SetEnvironmentVariable("USE_BAZEL_VERSION", version);
        }
    }

}
