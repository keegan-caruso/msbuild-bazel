using System.Runtime.InteropServices;

internal sealed partial class Qualification
{
    const string Library = "Library/bin/Release/net11.0/Library.dll";
    const string Reference = "Library/obj/Release/net11.0/ref/Library.dll";

    static JsonObject RemoteProducts(string root)
    {
        var result = new JsonObject();
        var files = Directory.EnumerateDirectories(root).Select(dir => Combine(dir, "bin/Release"))
            .Where(Directory.Exists).SelectMany(dir => Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories));
        foreach (var path in files.Append(Combine(root, Reference)))
        {
            int mode = OperatingSystem.IsWindows() ? (new FileInfo(path).IsReadOnly ? 292 : 438) : (int)File.GetUnixFileMode(path);
            result.Add(GetRelativePath(root, path).Replace('\\', '/'), new JsonArray(Digest(path), mode));
        }
        foreach (var name in new[] { Library, Reference, "App/bin/Release/net11.0/App.dll", "Tests/bin/Release/net11.0/Tests.dll" })
            Require(result.ContainsKey(name), "Missing product " + name);
        return result;
    }

    static string RemoteActions(string log, string strategy, bool cold, bool native)
    {
        var rows = ExecutionLogs.ExecutionLog(log, [], ["mnemonic", "runner", "cacheHit", "exitCode", "commandArgs", "digest"]).ToArray();
        var graph = rows.Single(r => Kind(r) == "MSBuildGraph");
        Require(rows.Any(r => Kind(r) == "TestRunner"), "No forced test in " + log);
        if (native) ExpectNativeTools(log, rows, OperatingSystem.IsWindows() ? "BuildLauncher.exe" : "ArtifactTools", cold, remote: true);
        foreach (var row in rows)
        {
            var kind = Kind(row);
            string? runner = (string?)row["runner"];
            bool hit = strategy == "recover" && kind != "TestRunner";
            Require((int?)row["exitCode"] is null or 0 && !string.IsNullOrEmpty(runner) &&
                (hit ? Hit(row) && runner == "remote cache hit" :
                !Hit(row) && (runner == "remote") == (strategy == "remote")), $"{log}: unexpected {kind} runner {runner}, hit {Hit(row)}");
        }
        var key = (string?)graph["digest"]?["hash"];
        if (strategy != "local") Require(!string.IsNullOrEmpty(key), "Missing remote graph action digest");
        return key ?? "";
    }

    static JsonObject ConfigureRemote(string client, string? tools)
    {
        var hashes = new JsonObject();
        var build = Combine(client, "BUILD.bazel");
        // The released Windows remote worker uses native helpers only.
        if (OperatingSystem.IsWindows())
            File.WriteAllText(build, File.ReadAllText(build).Replace("project = \"Tests/Tests.csproj\"",
                "assembly = \"Tests/bin/Release/net11.0/Tests.dll\""));
        if (tools != null || OperatingSystem.IsWindows()) WorkspaceFixtures.AddLayout(client);
        if (tools != null)
            hashes["ArtifactTools"] = Digest(WorkspaceFixtures.AddNativeTools(client, tools, RuntimeInformation.RuntimeIdentifier, "ArtifactTools"));
        return hashes;
    }

    internal static int Remote(string[] args)
    {
        var options = new Options(args);
        var executor = options.Required("executor");
        var bazel = Resolved(options.Required("bazel"));
        var tools = options.Value("native-tools");
        var seed = options.Value("recover") is string receipt ? Read(receipt) : null;
        var output = options.Paths(1).Single();
        bool windows = OperatingSystem.IsWindows(), native = windows || tools != null;
        if (windows ? RuntimeInformation.OSArchitecture != Architecture.X64 || tools != null || seed != null : !OperatingSystem.IsLinux())
            throw new ArgumentException("Expected Linux or Windows x64 with released helpers and no recovery seed");
        var boot = windows ? null : File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim();
        if (seed != null && (string?)seed["boot"] == boot) throw new ArgumentException("Recovery requires a separate client boot");
        Fresh(output);
        var client = WorkspaceFixtures.QuickstartWorkspace(Rules, Combine(output, "client"));
        var hashes = ConfigureRemote(client, tools);
        if (seed != null) Require(JsonNode.DeepEquals(hashes, seed["tools"]), "Native tool mismatch");
        var nonce = seed == null ? Guid.NewGuid() : Guid.Parse((string)seed["nonce"]!);
        var source = Combine(client, "Library/Message.cs");
        var initial = $"// RBE fixture {nonce}\n" + File.ReadAllText(source);
        var body = initial.Replace("=> \"Hello from MSBuild and Bazel\"", "=> string.Concat(\"Hello from \", \"MSBuild and Bazel\")");
        var api = body.Replace("public static string Text()", "public static int Revision => 2;\n    public static string Text()");
        Require(initial != body && body != api, "Quickstart edit anchors changed");
        HashSet<string> keys = [];
        JsonObject? previous = null;
        foreach (var (phase, content) in new[] { ("cold", initial), ("body", body), ("api", api) })
        {
            File.WriteAllText(source, content);
            JsonObject? local = null;
            foreach (var strategy in seed == null ? new[] { "local", "remote" } : ["recover"])
            {
                var prefix = Combine(output, phase + "-" + strategy);
                var log = prefix + ".json";
                List<string> command = ["--ignore_all_rc_files", "--max_idle_secs=120", "--host_jvm_args=-Xmx1024m",
                    "--output_base=" + Combine(output, strategy), "test", "//:tests", "--jobs=2", "--nocache_test_results",
                    "--test_output=errors", "--execution_log_json_file=" + log,
                    native ? "//:layout" : "--@rules_msbuild//msbuild:native_helpers=false"];
                if (strategy == "local") command.Add(windows ? "--spawn_strategy=local" : "--spawn_strategy=sandboxed");
                else
                {
                    command.AddRange(["--remote_download_outputs=all", "--modify_execution_info=TestRunner=+no-remote-cache"]);
                    if (seed != null)
                        command.AddRange(["--remote_cache=" + executor, "--noremote_upload_local_results", "--spawn_strategy=sandboxed"]);
                    else
                    {
                        command.AddRange(["--remote_executor=" + executor, "--spawn_strategy=remote", "--noremote_local_fallback"]);
                        if (phase == "cold") command.Add("--noremote_accept_cached");
                    }
                }
                var start = new ProcessStartInfo(bazel, command) { WorkingDirectory = client };
                start.Environment["USE_BAZEL_VERSION"] = QuickBazel;
                Invoke(start, prefix + ".log", 600);
                var key = RemoteActions(log, strategy, phase == "cold", native);
                if (native) Require(Digest(Combine(client, "bazel-bin/layout.layout/sdk.json")) == Digest(Combine(client, "global.json")), "Incorrect layout");
                var products = RemoteProducts(Combine(client, "bazel-bin/graph.graph/workspace"));
                Write(prefix + ".products.json", products);
                if (seed != null)
                {
                    Require(key == (string)seed["graph"]!, "Recovered graph digest differs");
                    Console.WriteLine($"PASS recovered {Compare(seed["products"]!.AsObject(), products)} products and reran tests");
                    return 0;
                }
                if (strategy == "local") { local = products; continue; }
                Require(keys.Add(key), "Repeated remote graph action digest");
                Compare(local!, products);
                if (previous == null)
                    Write(Combine(output, "seed.json"), new { nonce, boot, graph = key, products, tools = hashes });
                else
                    Require((string)previous[Library]![0]! != (string)products[Library]![0]! &&
                        ((string)previous[Reference]![0]! == (string)products[Reference]![0]!) == (phase == "body"),
                        "Unexpected implementation or reference change for " + phase);
                previous = products;
                Console.WriteLine($"PASS {phase}: {products.Count} products matched, local and remote tests executed");
            }
        }
        return 0;
    }
}
