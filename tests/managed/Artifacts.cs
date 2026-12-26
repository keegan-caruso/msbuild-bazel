using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

public abstract class ArtifactFixture : ToolFixture
{
    protected string Invoke(string operation, object request, string? argument = null, bool success = true,
        Dictionary<string, string?>? env = null, string? heldChild = null)
    {
        Write("request.json", JsonSerializer.Serialize(request));
        string[] args = [ArtifactRunner, operation, PathOf("request.json")];
        if (argument != null)
            args = [.. args, argument];

        var (code, stdout, stderr) = heldChild == null
            ? Run(Dotnet, args, env: env)
            : RunWithHeldChild(args, env ?? [], heldChild);
        Assert.True((code == 0) == success, stdout + stderr);
        return stdout + stderr;
    }

    private (int, string, string) RunWithHeldChild(string[] args, Dictionary<string, string?> env, string directory)
    {
        var start = new ProcessStartInfo(Dotnet, args)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        // This expected discovery failure must not overwrite the outer test's report.
        start.Environment["DOTNET_ROOT"] = SDK;
        foreach (var key in new[] { "XML_OUTPUT_FILE", "TEST_UNDECLARED_OUTPUTS_DIR", "COVERAGE_OUTPUT_FILE" })
            start.Environment.Remove(key);
        foreach (var (key, value) in env)
            start.Environment[key] = value;
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            // Wait only for process exit, independent of inherited stream handles.
            if (!process.WaitForExit(15000))
            {
                process.Kill();
                Assert.Fail("ArtifactTools exceeded the discovery lifecycle budget.");
            }
            if (!OperatingSystem.IsWindows())
            {
                var pid = int.Parse(File.ReadAllText(Path.Combine(directory, "pid")));
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    try
                    {
                        using var child = Process.GetProcessById(pid);
                        return child.HasExited;
                    }
                    catch (ArgumentException)
                    {
                        return true;
                    }
                }, 2000), "Discovery left a process holding the output pipe.");
            }
        }
        finally
        {
            File.WriteAllText(Path.Combine(directory, "release"), "");
            if (OperatingSystem.IsWindows())
                Assert.True(SpinWait.SpinUntil(() => File.Exists(Path.Combine(directory, "done")), 5000),
                    "Fixture child did not acknowledge release.");
        }
        return (process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    protected string CompileReporter(string assembly, string source)
    {
        var app = Directory.CreateDirectory(PathOf(assembly)).FullName;
        var project = Path.Combine(app, assembly + ".csproj");
        File.WriteAllText(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net11.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(app, "Program.cs"), source);
        var result = Run(Dotnet, ["build", project, "-c", "Release", "--disable-build-servers",
            "-p:NuGetAudit=false", "-p:RestoreSources=" + Root]);
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
        return Path.Combine(app, "bin", "Release", "net11.0");
    }

    protected string Manifest(params (string Key, string Value)[] entries)
    {
        static string Escape(string path) => path.Replace("\\", "\\b").Replace("\n", "\\n");
        Write("runfiles.manifest", string.Concat(entries.Select(e => $" {e.Key} {Escape(e.Value)}\n")));
        return PathOf("runfiles.manifest");
    }

    protected object RuntimeHost => new { directory = "host", entryPoint = Path.GetFileName(Dotnet) };
}

public sealed class Artifacts : ArtifactFixture
{
    private void ExpectBytes(string expected, string relative) =>
        Assert.Equal(Encoding.UTF8.GetBytes(expected), File.ReadAllBytes(PathOf(relative)));

    private string Reject(string operation, object request, string? argument = null) =>
        Invoke(operation, request, argument, success: false);

    [Fact]
    public void ProtocolRejectsUnknownAndMissingProtocol()
    {
        foreach (var testOptions in new object[] { new { protocol = "unknown" }, new { } })
            Assert.Contains("Unknown test protocol", Reject("test-protocol", new
            {
                entry = "app", assembly = "App", data = Array.Empty<object>(), testOptions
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
            entry = "app", assembly = "App", data = new[] { new { source = "data.txt", path = "input.txt" } },
            testOptions = (object)new { protocol = "mtp", allowEmpty = true }, runtimeHost = RuntimeHost
        };
        var env = new Dictionary<string, string?>
        {
            ["RULES_MSBUILD_RUNFILES"] = manifest, ["TEST_TMPDIR"] = temp,
            ["CORE_ROOT"] = "ambient", ["DOTNET_HOST_PATH"] = "ambient-host-must-not-be-used"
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
                ["RULES_MSBUILD_RUNFILES"] = manifest, ["TEST_TMPDIR"] = temp,
                ["TEST_TOTAL_SHARDS"] = "2", ["TEST_SHARD_INDEX"] = "0",
                ["DISCOVERY_PIPE_HOLD"] = child, ["CHILD_APP"] = assembly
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

    private static string Digest(string file) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));

    private JsonObject Package(string? extra = null)
    {
        var path = PathOf("example.nupkg");
        using (var archive = new ZipArchive(File.Create(path), ZipArchiveMode.Create))
        {
            void Add(string name, string text)
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.Write(text);
            }
            Add("Example.nuspec", "<package><metadata><id>Example</id><version>1.0.0</version></metadata></package>");
            Add("lib/net10.0/Example.dll", "fixture payload");
            if (extra != null)
                Add(extra, "escaped");
        }
        return new JsonObject
        {
            ["id"] = "Example", ["version"] = "1.0.0", ["archive"] = path, ["archiveSha256"] = Digest(path),
            ["contentHash"] = Convert.ToBase64String(SHA512.HashData(File.ReadAllBytes(path))), ["output"] = PathOf("package")
        };
    }

    private static string WrongHash => Convert.ToBase64String(Encoding.UTF8.GetBytes(new string('x', 64)));

    [Fact]
    public void LockedInventoryValidatesWithoutExpandingPackages()
    {
        var request = Package();
        var marker = PathOf("inventory.json");
        Invoke("validate-packages", new[] { request }, marker);
        Assert.False(Path.Exists(PathOf("package")));
        var expected = new JsonArray(new JsonObject
        {
            ["id"] = "example", ["version"] = "1.0.0",
            ["archiveSha256"] = request["archiveSha256"]!.DeepClone(), ["contentHash"] = request["contentHash"]!.DeepClone()
        });
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(Read("inventory.json"))));
        File.Delete(marker);
        (string, JsonNode, string)[] cases =
        [
            ("id", "Other", "identity differs"), ("version", "2.0.0", "identity differs"),
            ("archiveSha256", new string('0', 64), "locked archive hash"), ("contentHash", WrongHash, "locked content hash"),
            ("generated", true, "Expected a locked package")
        ];
        foreach (var (key, value, error) in cases)
        {
            var bad = request.DeepClone();
            bad[key] = value;
            Assert.Contains(error, Reject("validate-packages", new[] { request, bad }, marker));
            Assert.False(Path.Exists(marker));
            Assert.False(Path.Exists(PathOf("package")));
        }
    }

    [Fact]
    public void LockedInventoryRejectsUnsafeOrConflictingPaths()
    {
        var marker = PathOf("inventory.json");
        foreach (var (entry, error) in new[]
        {
            ("../outside", "Unsafe logical path"),
            ("LIB/net10.0/example.dll", "Duplicate package entry"),
            ("lib//net10.0/Example.dll", "Duplicate package entry"),
            (".nupkg.metadata", "Duplicate package entry"),
            ("lib/net10.0", "Conflicting package entry"),
            ("example.1.0.0.nupkg/child", "Conflicting package entry")
        })
        {
            Assert.Contains(error, Reject("validate-packages", new[] { Package(entry) }, marker));
            Assert.False(Path.Exists(marker));
            Assert.False(Path.Exists(PathOf("package")));
        }
    }

    [Fact]
    public void LockedPackageExtracts()
    {
        Invoke("extract", Package());
        Assert.Equal("fixture payload"u8.ToArray(), File.ReadAllBytes(PathOf("package/lib/net10.0/Example.dll")));
        Assert.Equal(File.ReadAllBytes(PathOf("example.nupkg")), File.ReadAllBytes(PathOf("package/example.1.0.0.nupkg")));
        Assert.False(File.Exists(PathOf("package/.example.1.0.0.nupkg.stage")));
    }

    [Fact]
    public void FailedExtractRemovesStagedArchive()
    {
        var request = Package();
        request["archiveSha256"] = new string('0', 64);
        Assert.Contains("locked archive hash", Reject("extract", request));
        Assert.False(File.Exists(PathOf("package/.example.1.0.0.nupkg.stage")));
        Assert.False(File.Exists(PathOf("package/example.1.0.0.nupkg")));
    }

    [Fact]
    public void HashAndIdentityFailClosed()
    {
        var request = Package();
        foreach (var (field, value, error) in new[]
        {
            ("archiveSha256", new string('0', 64), "locked archive hash"),
            ("contentHash", "eA==", "content hash"), ("contentHash", WrongHash, "locked content hash"),
            ("id", "Other", "identity differs")
        })
        {
            var bad = request.DeepClone();
            bad[field] = value;
            Assert.Contains(error, Reject("extract", bad));
        }
    }

    [Fact]
    public void TamperedArchiveCannotProduceValidation()
    {
        var request = Package();
        request["validationOutput"] = PathOf("validated.json");
        File.AppendAllText(PathOf("example.nupkg"), "tampered");
        Assert.Contains("locked archive hash", Reject("extract", request));
        Assert.False(Path.Exists(PathOf("validated.json")));
    }

    [Fact]
    public void ValidationOutputRequiresCompletePackageValidation()
    {
        var request = Package();
        var marker = PathOf("validated.json");
        request["validationOutput"] = marker;
        Invoke("extract", request);
        var validation = JsonNode.Parse(Read("validated.json"))!;
        foreach (var key in new[] { "archiveSha256", "contentHash" })
            Assert.True(JsonNode.DeepEquals(request[key], validation[key]));
        File.Delete(marker);
        request["id"] = "Other";
        Reject("extract", request);
        Assert.False(Path.Exists(marker));
    }

    [Fact]
    public void ZipTraversalIsRejected()
    {
        Assert.Contains("Unsafe logical path", Reject("extract", Package("../outside")));
        Assert.False(Path.Exists(PathOf("outside")));
    }

    [Fact]
    public void DuplicatePackageEntryIsRejected()
    {
        var request = Package("LIB/net10.0/example.dll");
        request["validationOutput"] = PathOf("validated.json");
        Assert.Contains("Duplicate package entry", Reject("extract", request));
        Assert.False(Path.Exists(PathOf("validated.json")));
    }

    [Fact]
    public void GeneratedPackageHasNoAcquiredHash()
    {
        var request = Package();
        request["generated"] = true;
        Reject("extract", request);
        request["archiveSha256"] = "";
        request["contentHash"] = "";
        Invoke("extract", request);
    }

    private string ManifestArgument => "@" + PathOf("manifest");

    private string Entry(string source, string path) => JsonSerializer.Serialize(new { source = PathOf(source), path }) + "\n";

    [Fact]
    public void LayoutConflictsAreRejected()
    {
        Write("a", "first");
        Write("b", "second");
        Write("manifest", Entry("a", "file") + Entry("b", "file"));
        Assert.Contains("Conflicting", Reject("layout", new { output = PathOf("layout") }, ManifestArgument));

        // Large files (>64 KiB) use streamed chunk comparison.
        var large = new byte[100_000];
        Array.Fill(large, (byte)'A');
        File.WriteAllBytes(PathOf("large-a"), large);
        File.WriteAllBytes(PathOf("large-b"), large);
        Write("manifest", Entry("large-a", "large") + Entry("large-b", "large"));
        Invoke("layout", new { output = PathOf("layout-equal") }, ManifestArgument);
        Assert.Equal(large, File.ReadAllBytes(PathOf("layout-equal/large")));

        large[^1] = (byte)'B';
        File.WriteAllBytes(PathOf("large-b"), large);
        Assert.Contains("Conflicting", Reject("layout", new { output = PathOf("layout-diff") }, ManifestArgument));
    }

    private const string Shared = "shared/Microsoft.NETCore.App/10.0.0";

    private JsonNode RuntimeRequest()
    {
        Write("A.dll", "owned assembly");
        Write("graph.json", """{"Version":3}""");
        Write("manifest", Entry("A.dll", Shared + "/A.dll"));
        return JsonSerializer.SerializeToNode(new
        {
            output = PathOf("runtime"), shared = Shared, frameworkName = "Microsoft.NETCore.App", version = "10.0.0",
            targetFramework = "net10.0", targetFrameworkMoniker = ".NETCoreApp,Version=v10.0", runtimeIdentifier = "linux-arm64",
            buildId = "source-commit", buildInfo = "source-runtime.json", graphContract = PathOf("graph.json"),
            managed = new Dictionary<string, object> { ["A.dll"] = new { project = "A.csproj", framework = "net10.0", path = "bin/A.dll" } },
            native = new { }, provenance = new { sourceCommit = "source-commit" }
        })!;
    }

    [Fact]
    public void RuntimeLayoutMetadataUsesDeclaredProducersAndActualContract()
    {
        var request = RuntimeRequest();
        Invoke("runtime-layout", request, ManifestArgument);
        var shared = "runtime/" + Shared + "/";
        ExpectBytes("owned assembly", shared + "A.dll");
        var deps = JsonNode.Parse(Read(shared + "Microsoft.NETCore.App.deps.json"))!;
        var target = deps["runtimeTarget"]!["name"]!.GetValue<string>();
        var assets = deps["targets"]![target]!["Microsoft.NETCore.App.Runtime.linux-arm64/10.0.0"]!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"A.dll":{}}"""), assets["runtime"]));
        Assert.Equal("source-commit\n10.0.0\n", Read(shared + ".version").ReplaceLineEndings("\n"));
        var info = JsonNode.Parse(Read("runtime/source-runtime.json"))!;
        Assert.True(JsonNode.DeepEquals(request["managed"], info["managed"]));
        Assert.Equal(Digest(PathOf("graph.json")), info["graphContractSha256"]!.GetValue<string>());
    }

    [Fact]
    public void WebRuntimeUsesMatchingCoreFramework()
    {
        var request = RuntimeRequest();
        const string shared = "shared/Microsoft.AspNetCore.App/10.0.0";
        request["shared"] = shared;
        request["frameworkName"] = "Microsoft.AspNetCore.App";
        Write("manifest", Entry("A.dll", shared + "/A.dll"));
        Invoke("runtime-layout", request, ManifestArgument);
        var options = JsonNode.Parse(Read("runtime/" + shared + "/Microsoft.AspNetCore.App.runtimeconfig.json"))!["runtimeOptions"]!;
        Assert.Equal("LatestPatch", options["rollForward"]!.GetValue<string>());
        Assert.Equal("Microsoft.NETCore.App", options["framework"]!["name"]!.GetValue<string>());
        Assert.Equal("10.0.0", options["framework"]!["version"]!.GetValue<string>());
    }

    [Fact]
    public void RuntimeMetadataRejectsConflictsAndEscapingNames()
    {
        var request = RuntimeRequest();
        var bad = request.DeepClone();
        bad["buildInfo"] = "../escape";
        Assert.Contains("Unsafe logical path", Reject("runtime-layout", bad, ManifestArgument));
        Assert.False(Path.Exists(PathOf("escape")));
        Write("conflict", "wrong metadata");
        Write("manifest", Entry("conflict", Shared + "/.version"));
        Assert.Contains("metadata conflicts", Reject("runtime-layout", request, ManifestArgument));
    }

    [Fact]
    public void NativeArchiveIntegrity()
    {
        var archive = PathOf("native.tar.gz");
        using (var stream = new GZipStream(File.Create(archive), CompressionMode.Compress))
        using (var tar = new TarWriter(stream))
        {
            foreach (var path in new[] { "usr/bin/tool", "etc/config" })
            {
                using var payload = new MemoryStream("tool"u8.ToArray());
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, path) { DataStream = payload });
            }
        }
        var request = new { archive, archiveSha256 = Digest(archive), output = PathOf("native") };
        Reject("native-toolchain", request with { archiveSha256 = new string('0', 64) });
        Invoke("native-toolchain", request);
        ExpectBytes("tool", "native/usr/bin/tool");
    }

    private const string GraphOutput = "graph-output";

    [Fact]
    public void GraphOutputRequiresDeclaredOwnership()
    {
        Write("workspace/source.txt", "source");
        Write("workspace/out/product.nupkg", "product");
        Write("contract.json", """{"Projects":{"App.csproj":{"Configurations":[{"OutputDirectories":["out"]}]}}}""");
        var request = new { contract = PathOf("contract.json"), workspace = PathOf("workspace"), path = "out/product.nupkg", output = PathOf("export/product.nupkg") };
        Invoke(GraphOutput, request);
        ExpectBytes("product", "export/product.nupkg");
        Assert.Contains("not declared", Reject(GraphOutput, request with { path = "source.txt" }));
        Assert.Contains("Missing graph output", Reject(GraphOutput, request with { path = "out/missing" }));
    }

    [Fact]
    public void GraphTreeRespectsTargetAndDirectoryBoundaries()
    {
        Write("workspace/out/publish/nested/App.dll", "app");
        Write("workspace/out/build.txt", "build");
        Write("contract.json", """
            {"Projects":{"App":{
                "OutputFiles":["out/build.txt"],
                "Configurations":[{"PublishDirectory":"out/publish","PackOutputFiles":["out/App.nupkg"]}]
            }}}
            """);
        var request = new { contract = PathOf("contract.json"), workspace = PathOf("workspace"), path = "out", output = PathOf("export"), directory = true, target = "Publish" };
        Invoke(GraphOutput, request);
        ExpectBytes("app", "export/publish/nested/App.dll");
        ExpectBytes("build", "export/build.txt");
        Assert.Contains("not declared: out/publish", Reject(GraphOutput, request with { target = "Pack" }));
        Directory.CreateDirectory(PathOf("workspace/out/publish-extra"));
        Assert.Contains("not declared: out/publish-extra", Reject(GraphOutput, request));
    }

    [Fact]
    public void GraphTreeOwnershipAndLinkRejection()
    {
        Directory.CreateDirectory(PathOf("workspace/out/empty"));
        Write("workspace/out/nested/reference.dll", "reference");
        Write("contract.json", """{"Projects":{"Bootstrap":{"OutputDirectories":["out"]}}}""");
        var request = new { contract = PathOf("contract.json"), workspace = PathOf("workspace") + "/", path = "out", output = PathOf("export"), directory = true };
        Invoke(GraphOutput, request);
        ExpectBytes("reference", "export/nested/reference.dll");
        Assert.True(Directory.Exists(PathOf("export/empty")));
        Assert.Contains("not declared", Reject(GraphOutput, request with { path = "other" }));
        Assert.Contains("Missing graph output", Reject(GraphOutput, request with { path = "out/missing" }));
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(PathOf("workspace/out/link"), PathOf("workspace/out/nested"));
            Assert.Contains("contains a link", Reject(GraphOutput, request));
            Assert.Contains("contains a link", Reject(GraphOutput, request with { path = "out/link/reference.dll", directory = false }));
        }
    }

    [Fact]
    public void GraphTreeAcceptsOnlyOneBazelFileLink()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Bazel Linux sandbox file links");
        Directory.CreateDirectory(PathOf("workspace/out"));
        Write("artifact", "reference");
        File.CreateSymbolicLink(PathOf("workspace/out/A.dll"), PathOf("artifact"));
        Write("contract.json", """{"Projects":{"A":{"OutputDirectories":["out"]}}}""");
        var request = new { contract = PathOf("contract.json"), workspace = PathOf("workspace"), path = "out", output = PathOf("export"), directory = true, bazelInputs = true };
        Invoke(GraphOutput, request);
        ExpectBytes("reference", "export/A.dll");
        File.Delete(PathOf("artifact"));
        File.CreateSymbolicLink(PathOf("artifact"), request.contract);
        Assert.Contains("contains a link", Reject(GraphOutput, request));
    }

    [Fact]
    public void RestoreTreeExportUsesRestoreOwnership()
    {
        Write("prepared/obj/project.assets.json", "{}");
        Write("prepared/build.dll", "build");
        Write("contract.json", """{"Projects":{"A":{"OutputFiles":["build.dll"]}},"Restore":{"Outputs":["obj/project.assets.json"]}}""");
        var request = new { contract = PathOf("contract.json"), workspace = PathOf("prepared"), path = "obj", output = PathOf("export"), directory = true, restore = true };
        Invoke(GraphOutput, request);
        ExpectBytes("{}", "export/project.assets.json");
        Assert.Contains("not declared", Reject(GraphOutput, request with { path = "build.dll", directory = false }));
        Assert.Contains("not declared", Reject(GraphOutput, request with { restore = false }));
    }

    [Fact]
    public void GraphTreeCanCombineExplicitFileOwners()
    {
        Write("workspace/refs/A.dll", "A");
        Write("workspace/refs/B.dll", "B");
        Write("contract.json", """{"Projects":{"A":{"OutputFiles":["refs/A.dll"]},"B":{"OutputFiles":["refs/B.dll"]}}}""");
        var request = new { contract = PathOf("contract.json"), workspace = PathOf("workspace"), path = "refs", output = PathOf("export"), directory = true };
        Invoke(GraphOutput, request);
        Assert.Equal(["A.dll", "B.dll"], Directory.EnumerateFileSystemEntries(request.output).Select(Path.GetFileName).Order());
        Write("workspace/refs/unowned.txt", "not a product");
        Assert.Contains("not declared", Reject(GraphOutput, request));
    }

    [Fact]
    public void ContractSelectionProjectsPartitionWithoutGraphBuild()
    {
        Write("contract.json", """
            {
              "Version": 3,
              "Entry": "App.csproj",
              "SdkVersion": "11.0.100",
              "Properties": {},
              "SharedInputs": ["global.json"],
              "DefinitionDigests": {
                "App.csproj": "aaa",
                "Lib.csproj": "bbb",
                "Unused.csproj": "ccc"
              },
              "PartitionReferences": {
                "App.csproj": ["Lib.csproj"],
                "Lib.csproj": [],
                "Unused.csproj": []
              },
              "Projects": {
                "App.csproj": {
                  "Inputs": ["App.csproj"],
                  "OutputDirectories": [],
                  "Configurations": [{
                    "Properties": {},
                    "Inputs": ["App.csproj", "App.cs"],
                    "OutputDirectories": ["app"],
                    "ReferenceBoundary": true
                  }]
                },
                "Lib.csproj": {
                  "Inputs": ["Lib.csproj"],
                  "OutputDirectories": [],
                  "Configurations": [{
                    "Properties": {},
                    "Inputs": ["Lib.csproj", "Lib.cs"],
                    "OutputDirectories": ["lib"],
                    "ReferenceBoundary": true
                  }]
                },
                "Unused.csproj": {
                  "Inputs": ["Unused.csproj"],
                  "OutputDirectories": [],
                  "Configurations": [{
                    "Properties": {},
                    "Inputs": ["Unused.csproj", "Unused.cs"],
                    "OutputDirectories": ["unused"],
                    "ReferenceBoundary": true
                  }]
                }
              }
            }
            """);
        var output = PathOf("app.contract.json");
        Write("selection.json", JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [output] = new
            {
                Entries = new[] { "App.csproj" },
                Projects = new[] { "App.csproj", "Lib.csproj" },
                ExternalProjects = new Dictionary<string, object>
                {
                    ["Lib.csproj"] = new
                    {
                        Framework = "net11.0",
                        Implementation = "lib/Lib.dll",
                        Reference = "obj/ref/Lib.dll",
                        Symbols = "lib/Lib.pdb",
                        ResolveDependencies = false,
                        ReferenceOnly = false,
                    }
                }
            }
        }));
        var (code, stdout, stderr) = Run(Dotnet, [ArtifactRunner, "select", PathOf("contract.json"), PathOf("selection.json")]);
        Assert.True(code == 0, stdout + stderr);
        var selected = JsonNode.Parse(File.ReadAllText(output))!.AsObject();
        Assert.Equal("App.csproj", selected["Entry"]!.GetValue<string>());
        Assert.Equal(["App.csproj", "Lib.csproj"], selected["Projects"]!.AsObject().Select(pair => pair.Key).Order());
        Assert.Equal(["App.csproj", "Lib.csproj"], selected["DefinitionDigests"]!.AsObject().Select(pair => pair.Key).Order());
        var libInputs = selected["Projects"]!["Lib.csproj"]!["Configurations"]![0]!["Inputs"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Equal(["Lib.csproj", ".graph-refs/lib/Lib.dll"], libInputs);

        // Multiple partitions projected in one selection remain isolated.
        var appOut = PathOf("multi-app.contract.json");
        var libOut = PathOf("multi-lib.contract.json");
        Write("multi-selection.json", JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [appOut] = new
            {
                Entries = new[] { "App.csproj" },
                Projects = new[] { "App.csproj", "Lib.csproj" },
                ExternalProjects = new Dictionary<string, object>
                {
                    ["Lib.csproj"] = new { Framework = "net11.0", Implementation = "lib/Lib.dll" }
                }
            },
            [libOut] = new
            {
                Entries = new[] { "Lib.csproj" },
                Projects = new[] { "Lib.csproj" },
                ExternalProjects = new Dictionary<string, object>()
            }
        }));
        var multi = Run(Dotnet, [ArtifactRunner, "select", PathOf("contract.json"), PathOf("multi-selection.json")]);
        Assert.True(multi.Code == 0, multi.Stdout + multi.Stderr);
        var appSelected = JsonNode.Parse(File.ReadAllText(appOut))!.AsObject();
        var libSelected = JsonNode.Parse(File.ReadAllText(libOut))!.AsObject();
        Assert.Equal("11.0.100", appSelected["SdkVersion"]!.GetValue<string>());
        Assert.Equal("11.0.100", libSelected["SdkVersion"]!.GetValue<string>());
        Assert.Equal(["Lib.csproj", "Lib.cs"],
            libSelected["Projects"]!["Lib.csproj"]!["Configurations"]![0]!["Inputs"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal(["Lib.csproj"], libSelected["PartitionReferences"]!.AsObject().Select(p => p.Key).ToArray());
        Assert.Equal(["App.csproj", "Lib.csproj"], appSelected["PartitionReferences"]!.AsObject().Select(p => p.Key).Order().ToArray());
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
    }

    [Fact]
    public void GraphDispatchKeepsPreparedRestoreSeparateFromPartitionAssets()
    {
        if (OperatingSystem.IsWindows())
            return;

        Write("sdk/dotnet", """
            #!/bin/sh
            set -eu
            test -z "${RULES_MSBUILD_PARTITION_ASSETS:-}"
            case "$3" in
                prepare)
                    mkdir -p "$7"
                    cp "$4/source.txt" "$7/manifest.json"
                    ;;
                action)
                    test "$7" = Build
                    test "$8" = --publish
                    cp "$RULES_MSBUILD_GRAPH_PREPARED_RESTORE/manifest.json" "$9/receipt"
                    ;;
                *) exit 1 ;;
            esac
            """);
        File.SetUnixFileMode(PathOf("sdk/dotnet"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        Write("source.txt", "declared");
        foreach (bool prepare in new[] { true, false })
        {
            Invoke("graph", new
            {
                dotnet = PathOf("sdk/dotnet"),
                runner = "runner",
                output = PathOf(prepare ? "restore tree" : "build"),
                contract = "contract.json",
                target = "Build",
                prepare,
                prepared = prepare ? null : PathOf("restore tree"),
                inputs = new[] { new { source = PathOf("source.txt"), destination = "source.txt" } }
            });
        }
        Assert.Equal("declared", Read("build/receipt"));
        Assert.False(Directory.Exists(PathOf("restore tree/workspace")));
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
        var (code, _, stderr) = Run(Dotnet, [ArtifactRunner, "explain", Root, "//:app"],
            env: new Dictionary<string, string?> { ["RULES_MSBUILD_BAZEL"] = bazel });
        Assert.NotEqual(0, code);
        Assert.Contains("Process cancelled by SIG" + signal, stderr);
    }

    [Fact]
    public void UnifiedArtifactToolsHandlesExplainCopy()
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
        var comparison = Run(Dotnet, [ArtifactRunner, "explain", Root, "//:app", PathOf("before.json"), PathOf("after.json")]);
        Assert.True(comparison.Code == 0, comparison.Stdout + comparison.Stderr);
        Assert.Equal(2, comparison.Stdout.Split("MSBuildGraph //:app").Length - 1);
        Assert.NotEqual(0, Run(Dotnet, [ArtifactRunner, "profile", Root, "//:app", PathOf("after.json")]).Code);

        Write("src/App.dll", "payload");
        var (copyCode, copyOut, copyErr) = Run(Dotnet, [ArtifactRunner, "copy", PathOf("src"), PathOf("copied"), "App.dll"]);
        Assert.True(copyCode == 0, copyOut + copyErr);
        Assert.Equal("payload", Read("copied/App.dll"));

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
