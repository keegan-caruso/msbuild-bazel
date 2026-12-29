using System.Diagnostics;
using System.Text.Json;

public sealed class Artifacts : ArtifactFixture
{
    [Fact]
    public void ProtocolRejectsUnknownAndMissingProtocol()
    {
        foreach (var testOptions in new object[] { new { protocol = "unknown" }, new { } })
            Assert.Contains("Unknown test protocol", Reject("test-protocol", new
            {
                entry = "app",
                assembly = "App",
                data = Array.Empty<object>(),
                testOptions
            }));
    }

    [Fact]
    public void UnknownDiagnosticCommandIsRejected()
    {
        Write("launch.json", """{"command":"unexpected","target":"//:app"}""");
        var result = Run(Dotnet, [ArtifactRunner, "unused"], env: new Dictionary<string, string?>
        {
            ["BUILD_WORKSPACE_DIRECTORY"] = Root,
            ["RULES_MSBUILD_LAUNCH_REQUEST"] = "request",
            ["RUNFILES_MANIFEST_FILE"] = Manifest(("request", PathOf("launch.json")))
        });
        Assert.NotEqual(0, result.Code);
        Assert.Contains("Unknown diagnostic command", result.Stderr);
    }

    [Fact]
    public void ApplyRequiresPreparedAssets()
    {
        Write("request.json", JsonSerializer.Serialize(new
        {
            dotnet = Dotnet,
            runner = "runner",
            output = PathOf("output"),
            contract = "manifest",
            target = "Build",
            partitionRestore = "apply",
            inputs = Array.Empty<object>()
        }));
        var result = Run(Dotnet, [ArtifactRunner, "graph", PathOf("request.json")]);
        Assert.NotEqual(0, result.Code);
        Assert.Contains("requires prepared assets", result.Stderr);
        Assert.False(Directory.Exists(PathOf("output")));
    }

    [Fact]
    public void ProtocolRejectsInvalidShardEnvironment()
    {
        var request = new { entry = "app", assembly = "App", data = Array.Empty<object>(), testOptions = new { protocol = "mtp" } };
        foreach (var (total, index) in new[] { ("0", "0"), ("2", "-1"), ("2", "2"), ("bad", "0"), ("2", "") })
        {
            var env = new Dictionary<string, string?> { ["TEST_TOTAL_SHARDS"] = total, ["TEST_SHARD_INDEX"] = index };
            Assert.Contains("Invalid TEST_TOTAL_SHARDS/TEST_SHARD_INDEX", Invoke("test-protocol", request, success: false, env: env));
        }
    }

    [Fact]
    public void LegacyRunCommandIsRejected() => Assert.Contains("Unrecognized command or argument 'run'", Reject("run", new { }));

    [Fact]
    public void ProtocolUsesDeclaredHostAndStagesInputs()
    {
        Write("data.txt", "input");
        var app = CompileReporter("App", $$"""
            using System.Diagnostics;
            if (args is ["hold"])
            {
                SpinWait.SpinUntil(() => File.Exists("release"), 30000);
                var done = Path.GetFullPath("done");
                Directory.SetCurrentDirectory(Path.GetTempPath());
                File.WriteAllText(done, "released");
                return 0;
            }
            if (Environment.GetEnvironmentVariable("DISCOVERY_PIPE_HOLD") is { } dir && args.Contains("--list-tests"))
            {
                var start = new ProcessStartInfo(Environment.ProcessPath!, [Environment.GetEnvironmentVariable("CHILD_APP")!, "hold"])
                {
                    WorkingDirectory = dir
                };
                using var child = Process.Start(start)!;
                File.WriteAllText(Path.Combine(dir, "pid"), child.Id.ToString());
                return 0;
            }
            var host = Environment.GetEnvironmentVariable("DOTNET_ROOT");
            if (host != {{JsonSerializer.Serialize(SDK)}}) return 21;
            if (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") != Path.Combine(host!, {{JsonSerializer.Serialize(Path.GetFileName(Dotnet))}})) return 22;
            if (Environment.GetEnvironmentVariable("DOTNET_MULTILEVEL_LOOKUP") != "0") return 23;
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CORE_ROOT"))) return 24;
            if (!File.Exists("App.dll") || File.ReadAllText("input.txt") != "input") return 25;
            if (File.GetAttributes("App.dll").HasFlag(FileAttributes.ReadOnly) ||
                File.GetAttributes("input.txt").HasFlag(FileAttributes.ReadOnly)) return 27;
            if (args is ["application"]) return 0;
            if (args.Contains("--list-tests"))
            {
                if (!args.Contains("--filter=selected")) return 30;
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
                {
                    schemaVersion = 1, tests = new[] { new { uid = "id", displayName = "selected" } }
                }));
                return 0;
            }
            if (args.Contains("--filter=selected")) return 31;
            if (args is ["a b", "x'y"])
            {
                if (Environment.GetEnvironmentVariable("RULES_MSBUILD_LAUNCH_REQUEST") != null) return 29;
                File.WriteAllText("out/proof", "ok");
                return 7;
            }
            var index = Array.IndexOf(args, "--results-directory");
            var results = index >= 0 ? args[index + 1] : args.Single(arg => arg.StartsWith("/ResultsDirectory:"))[18..];
            if (index < 0 && File.GetAttributes("adapter.props").HasFlag(FileAttributes.ReadOnly)) return 28;
            File.WriteAllText(Path.Combine(results, "results.trx"),
                "<TestRun xmlns='http://microsoft.com/schemas/VisualStudio/TeamTest/2010'><ResultSummary outcome='Completed'><Counters total='0'/></ResultSummary></TestRun>");
            return 0;
            """);
        var assembly = Path.Combine(app, "App.dll");
        Write("adapters/adapter.props", "adapter");
        var temp = Directory.CreateDirectory(PathOf("test-tmp")).FullName;
        var manifest = Manifest(("app", app), ("data.txt", PathOf("data.txt")), ("host", SDK),
            ("runner", assembly), ("adapters", PathOf("adapters")), ("request", PathOf("executable.json")));
        var request = new
        {
            entry = "app",
            assembly = "App",
            data = new[] { new { source = "data.txt", path = "input.txt" } },
            testOptions = (object)new { protocol = "mtp", allowEmpty = true },
            runtimeHost = RuntimeHost
        };
        var env = new Dictionary<string, string?>
        {
            ["RULES_MSBUILD_RUNFILES"] = manifest,
            ["TEST_TMPDIR"] = temp,
            ["CORE_ROOT"] = "ambient",
            ["DOTNET_HOST_PATH"] = "ambient-host-must-not-be-used"
        };
        FileInfo[] sources = [new(PathOf("adapters/adapter.props")), new(PathOf("data.txt")), new(assembly)];
        try
        {
            foreach (var file in sources)
                file.IsReadOnly = true;
            Write("executable.json", JsonSerializer.Serialize(request with
            {
                testOptions = new { protocol = "executable", expectedExitCode = 7, outputDirectories = new[] { "out" } }
            }));
            var result = Run(Dotnet, [ArtifactRunner, "a b", "x'y"], env: new Dictionary<string, string?>(env)
            {
                ["RULES_MSBUILD_LAUNCH_REQUEST"] = "request",
                ["RUNFILES_MANIFEST_FILE"] = manifest,
                ["TEST_UNDECLARED_OUTPUTS_DIR"] = PathOf("results")
            });
            Assert.True(result.Code == 0, result.Stdout + result.Stderr);
            Assert.Equal("ok", Read("results/files/out/proof"));
            var direct = Run(Dotnet, [ArtifactRunner, "test-protocol", PathOf("executable.json"), "a b", "x'y"], env: env);
            Assert.True(direct.Code == 0, direct.Stdout + direct.Stderr);
            Invoke("test-protocol", request with { testOptions = new { protocol = "application" } }, "application", env: env);
            Invoke("test-protocol", request, env: env);
            for (var shard = 0; shard < 2; shard++)
            {
                Invoke("test-protocol", request with { testOptions = new { protocol = "mtp", filterArgument = "--filter", allowEmpty = true } },
                    "--filter=selected", env: new(env) { ["TEST_TOTAL_SHARDS"] = "2", ["TEST_SHARD_INDEX"] = shard.ToString() });
            }
            var vstest = new { protocol = "vstest", allowEmpty = true, runner = "runner", adapters = new[] { "adapters" } };
            Invoke("test-protocol", request with { testOptions = vstest }, env: env);

            var child = Directory.CreateDirectory(PathOf("discovery-child")).FullName;
            var watch = Stopwatch.StartNew();
            var log = Invoke("test-protocol", request, success: false, heldChild: child, env: new()
            {
                ["RULES_MSBUILD_RUNFILES"] = manifest,
                ["TEST_TMPDIR"] = temp,
                ["TEST_TOTAL_SHARDS"] = "2",
                ["TEST_SHARD_INDEX"] = "0",
                ["DISCOVERY_PIPE_HOLD"] = child,
                ["CHILD_APP"] = assembly
            });
            Assert.Contains("Test discovery output streams remained open after process exit", log);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15));
            Assert.Empty(Directory.EnumerateFileSystemEntries(temp));
            foreach (var file in sources)
            {
                file.Refresh();
                Assert.True(file.IsReadOnly);
            }
        }
        finally
        {
            foreach (var file in sources)
                file.IsReadOnly = false;
        }
    }

    [Fact]
    public void SingleShardTouchesStatusFileWithoutRunningDiscovery()
    {
        var app = CompileReporter("SingleShardApp", """
            if (args.Contains("--list-tests"))
            {
                Console.Error.WriteLine("Discovery must not run for a single shard");
                return 99;
            }
            var index = Array.IndexOf(args, "--results-directory");
            var results = args[index + 1];
            File.WriteAllText(Path.Combine(results, "results.trx"),
                "<TestRun xmlns='http://microsoft.com/schemas/VisualStudio/TeamTest/2010'><ResultSummary outcome='Completed'><Counters total='0'/></ResultSummary></TestRun>");
            return 0;
            """);
        var temp = Directory.CreateDirectory(PathOf("shard-tmp")).FullName;
        var statusFile = PathOf("shard-status");
        var manifest = Manifest(("app", app), ("host", SDK));
        var request = new
        {
            entry = "app",
            assembly = "SingleShardApp",
            data = Array.Empty<object>(),
            testOptions = new { protocol = "mtp", allowEmpty = true },
            runtimeHost = RuntimeHost
        };
        Invoke("test-protocol", request, env: new()
        {
            ["RULES_MSBUILD_RUNFILES"] = manifest,
            ["TEST_TMPDIR"] = temp,
            ["TEST_TOTAL_SHARDS"] = "1",
            ["TEST_SHARD_INDEX"] = "0",
            ["TEST_SHARD_STATUS_FILE"] = statusFile
        });
        Assert.True(File.Exists(statusFile));
        Invoke("test-protocol", request, env: new()
        {
            ["RULES_MSBUILD_RUNFILES"] = manifest,
            ["TEST_TMPDIR"] = temp,
            ["TEST_TOTAL_SHARDS"] = "1",
            ["TEST_SHARD_INDEX"] = "0",
            ["TEST_SHARD_STATUS_FILE"] = "",
            ["TEST_UNDECLARED_OUTPUTS_DIR"] = ""
        });
    }

    [Fact]
    public void StagePackagesPreservesDeclaredModesWithoutChmoddingSource()
    {
        var source = PathOf("prepared");
        var staging = PathOf("staged");
        Write("prepared/.nuget/pkg/tool", "payload");
        var mode = 0b111_101_101; // 0755
        Write("prepared/manifest.json", JsonSerializer.Serialize(new
        {
            Version = 1,
            Key = "k",
            SdkDigest = "s",
            Files = new Dictionary<string, object>
            {
                [".nuget/pkg/tool"] = new { Digest = "d", Mode = mode }
            }
        }));
        if (!OperatingSystem.IsLinux())
        {
            var unsupported = Run(Dotnet, [ArtifactRunner, "stage-packages", source, staging]);
            Assert.NotEqual(0, unsupported.Code);
            return;
        }
        File.SetUnixFileMode(PathOf("prepared/.nuget/pkg/tool"), (UnixFileMode)mode);
        var noop = Run(Dotnet, [ArtifactRunner, "stage-packages", source, staging]);
        Assert.True(noop.Code == 0, noop.Stdout + noop.Stderr);
        Assert.False(Directory.Exists(staging));

        File.SetUnixFileMode(PathOf("prepared/.nuget/pkg/tool"), (UnixFileMode)0b100_100_100);
        var staged = Run(Dotnet, [ArtifactRunner, "stage-packages", source, staging]);
        Assert.True(staged.Code == 0, staged.Stdout + staged.Stderr);
        Assert.Equal((UnixFileMode)mode, File.GetUnixFileMode(PathOf("staged/.nuget/pkg/tool")));
        Assert.Equal((UnixFileMode)0b100_100_100, File.GetUnixFileMode(PathOf("prepared/.nuget/pkg/tool")));
    }

    [Theory]
    [InlineData("INT")]
    [InlineData("TERM")]
    public void DiagnosticBuildAbortsOnSignal(string signal)
    {
        if (OperatingSystem.IsWindows())
            return;

        Write("bazel", $"""
            #!/bin/sh
            sleep 0.1
            kill -{signal} "$PPID"
            exec sleep 5
            """);
        var bazel = PathOf("bazel");
        File.SetUnixFileMode(bazel, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var (code, stdout, stderr) = Run(Dotnet, [ArtifactRunner, "profile", Root, "//:app"],
            env: new Dictionary<string, string?> { ["RULES_MSBUILD_BAZEL"] = bazel });
        Assert.NotEqual(0, code);
        Assert.Contains("Process cancelled by SIG" + signal, stderr);
        Assert.DoesNotContain("Build elapsed", stdout);
    }

    [Fact]
    public void UnifiedArtifactToolsHandlesExplainProfileCopyAndInstall()
    {
        Write("before.json", """
            {"mnemonic":"MSBuildGraph","targetLabel":"//:app","runner":"sandbox","cacheHit":false,"listedOutputs":["bazel-out/bin/app"],"inputs":[{"path":"App/Program.cs","digest":{"hash":"aaa"}}]}
            """);
        Write("after.json", """
            {"mnemonic":"MSBuildGraph","targetLabel":"//:app","runner":"sandbox","cacheHit":false,"listedOutputs":["bazel-out/bin/app"],"inputs":[{"path":"App/Program.cs","digest":{"hash":"bbb"}}]}
            """);
        var (explainCode, explainOut, explainErr) = Run(Dotnet, [ArtifactRunner, "explain", Root, "//:app", PathOf("before.json"), PathOf("after.json")]);
        Assert.True(explainCode == 0, explainOut + explainErr);
        Assert.Contains("MSBuildGraph", explainOut);
        Assert.Contains("App/Program.cs", explainOut);

        Write("after.json", Read("after.json") + new string(' ', 65536) + "\n" + Read("after.json"));
        var (profileCode, profileOut, profileErr) = Run(Dotnet, [ArtifactRunner, "profile", Root, "//:app", PathOf("after.json")]);
        Assert.True(profileCode == 0, profileOut + profileErr);
        Assert.Contains("MSBuildGraph", profileOut);
        Assert.Contains("Recorded actions 2", profileOut);

        var (legacyCode, _, _) = Run(Dotnet, [ArtifactRunner, Root, Root, "--profile", "//:app", PathOf("after.json")]);
        Assert.NotEqual(0, legacyCode);

        Write("src/App.dll", "payload");
        var (copyCode, copyOut, copyErr) = Run(Dotnet, [ArtifactRunner, "copy", PathOf("src"), PathOf("copied"), "App.dll"]);
        Assert.True(copyCode == 0, copyOut + copyErr);
        Assert.Equal("payload", Read("copied/App.dll"));

        var (installCode, installOut, installErr) = Run(Dotnet, [ArtifactRunner, "install", PathOf("src/App.dll"), PathOf("installed.dll")]);
        Assert.True(installCode == 0, installOut + installErr);
        Assert.Equal("payload", Read("installed.dll"));
    }

    [Fact]
    public void OldCompilationDispatchIsRemoved() => Assert.Contains("Unrecognized command or argument 'build'", Reject("build", new { }));

    [Fact]
    public void HelpOptionDescribesUnifiedCommands()
    {
        var (code, stdout, stderr) = Run(Dotnet, [ArtifactRunner, "--help"]);
        Assert.True(code == 0, stdout + stderr);
        Assert.Contains("validate-packages", stdout);
        Assert.Contains("test-protocol", stdout);
        Assert.Contains("graph", stdout);
        Assert.Contains("explain", stdout);
    }
}
