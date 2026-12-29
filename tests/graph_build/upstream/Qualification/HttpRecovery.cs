using System.Runtime.InteropServices;
using System.Security.Cryptography;

internal static partial class Program
{
    const string Toolchain = "MSBuildNativeToolchainPackages";
    const string ToolRoot = "bazel-bin/native/tools.root";
    static readonly Dictionary<string, int> ProductActions = new()
    {
        ["RuntimeNative"] = 3, ["MSBuildGraph"] = 3, ["MSBuildGraphRestore"] = 1, ["RuntimeNativeVersions"] = 1,
    };

    // Record every directory, link target and permission bit. Only Bazel-created
    // root convenience links may be excluded from the audited input closure.
    static JsonObject Tree(string root, bool inputs = false)
    {
        var result = new JsonObject();
        HashSet<string> convenience = ["bazel-bin", "bazel-out", "bazel-testlogs", "bazel-" + GetFileName(root)];
        void Visit(string dir)
        {
            foreach (var file in new DirectoryInfo(dir).EnumerateFileSystemInfos().OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                string key = GetRelativePath(root, file.FullName);
                if (inputs)
                {
                    if (file.LinkTarget != null && convenience.Contains(key)) continue;
                    Require(file.LinkTarget == null && file.Name is not ("bin" or "obj" or ".nuget" or ".graph-tools"),
                        "Workspace contains links or outputs: " + key);
                }
                if (file.LinkTarget is string link) result[key] = new JsonObject { ["link"] = link };
                else if (file is DirectoryInfo)
                {
                    result[key] = new JsonObject
                    {
                        ["directory"] = true, ["mode"] = OperatingSystem.IsWindows() ? 511 : (int)file.UnixFileMode & 511,
                    };
                    Visit(file.FullName);
                }
                else result[key] = Products.Fingerprint(file.FullName);
            }
        }
        Visit(root);
        return result;
    }

    static void CopyClosure(string source, string target, JsonObject manifest)
    {
        Fresh(target);
        Directory.CreateDirectory(target);
        foreach (var (name, entry) in manifest)
        {
            var path = Combine(target, name);
            if (entry!.Flag("directory")) Directory.CreateDirectory(path);
            else File.Copy(LocalFile(source, name), path);
        }
        if (!OperatingSystem.IsWindows())
            foreach (var (name, entry) in manifest.Reverse().Where(p => p.Value!.Flag("directory")))
                File.SetUnixFileMode(Combine(target, name), (UnixFileMode)(int)entry!["mode"]!);
        Require(JsonNode.DeepEquals(Tree(target, inputs: true), manifest), "Input closure changed during copying");
    }

    static JsonNode RuntimeLayout(string root)
    {
        var archiveSha256 = Digest(Combine(root, "bazel-bin/runtime_package.tar.gz"));
        var files = Tree(Combine(root, "bazel-bin/app_source_runtime.layout"));
        var fileCount = files.Count(p => p.Value!["sha256"] != null);
        Require(fileCount > 100, "Expected complete runtime layout");
        return JsonSerializer.SerializeToNode(new { archiveSha256, fileCount, files })!;
    }

    static string TreeDigest(JsonObject manifest)
    {
        // Preserve the sorted, space-separated JSON representation in prior reports.
        static string Entry(KeyValuePair<string, JsonNode?> pair)
        {
            var attrs = pair.Value!.AsObject().OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => JsonSerializer.Serialize(p.Key) + ": " + p.Value!.ToJsonString());
            return JsonSerializer.Serialize(pair.Key) + ": {" + string.Join(", ", attrs) + "}";
        }
        var text = "{" + string.Join(", ", manifest.OrderBy(p => p.Key, StringComparer.Ordinal).Select(Entry)) + "}";
        return Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(text)));
    }

    static JsonNode VerifyRecovery(List<JsonObject> actions, List<JsonObject> cold, string producer, string consumer)
    {
        static bool Unpack(JsonObject row) => (string?)row["mnemonic"] == Toolchain && (string?)row["targetLabel"] == "//native:tools";
        static JsonArray Outputs(JsonObject row) => new(row["actualOutputs"]!.AsArray()
            .OrderBy(o => o!.Text("path"), StringComparer.Ordinal).Select(o => o!.DeepClone()).ToArray());
        var local = actions.Where(row => !RemoteHit(row)).ToArray();
        Require(local.Length == 1 && Unpack(local[0]) && local[0].Text("runner") == "processwrapper-sandbox",
            "Unexpected local recovery spawn");
        var original = cold.Where(Unpack).ToArray();
        Require(original.Length == 1 && local[0]["actualOutputs"] is JsonArray { Count: > 0 } &&
            JsonNode.DeepEquals(Outputs(local[0]), Outputs(original[0])), "Local package preparation output digests differ");
        var expected = Tree(Combine(producer, ToolRoot));
        var actual = Tree(Combine(consumer, ToolRoot));
        Require(expected.Count != 0 && JsonNode.DeepEquals(expected, actual), "Local package preparation bytes, modes or links differ");
        VerifyProductActions(actions);
        return JsonSerializer.SerializeToNode(new
        {
            remoteHits = actions.Count - 1,
            localPreparation = new
            {
                mnemonic = Toolchain, targetLabel = "//native:tools", reason = "Local archive assembly preserves empty symlink targets",
                treeEntries = actual.Count, treeSha256 = TreeDigest(actual), matchesColdBytesModesLinks = true,
            },
        })!;
    }

    static void VerifyProductActions(List<JsonObject> actions)
    {
        foreach (var (key, count) in ProductActions)
        {
            var matches = actions.Where(row => row.Text("mnemonic") == key).ToList();
            Require(matches.Count == count && matches.All(RemoteHit), "Expected remote producer recovery: " + key);
        }
    }

    static void HttpRecovery(Options options)
    {
        var args = options.Arguments(2);
        var source = Absolute(args[0]);
        var folder = Absolute(args[1]);
        var rules = Absolute(options["--rules"]);
        var bazel = Absolute(options["--bazel"]);
        var timeout = int.Parse(options.Get("--phase-timeout") ?? "9000");
        Require(OperatingSystem.IsLinux() && RuntimeInformation.OSArchitecture == Architecture.X64, "Requires native Linux x64");
        Require(Directory.Exists(source) && File.Exists(bazel) && timeout > 0, "Expected existing workspace and launcher, positive timeout");
        Fresh(folder);
        Separate(source, folder);
        var revision = Output(Start(rules, "git", "rev-parse", "HEAD")).Trim();
        Require(revision.Length == 40 && revision == options["--expected-revision"], "Rules must match the full expected revision");
        Require(Output(Start(rules, "git", "status", "--porcelain")).Trim() == "", "Rules checkout must be clean");
        Directory.CreateDirectory(folder);
        Require(Drive(folder).AvailableFreeSpace >= 45L << 30, "At least 45 GiB free is required");
        var manifest = Tree(source, inputs: true);
        Write(Combine(folder, "input-manifest.json"), manifest);
        var producer = Combine(folder, "producer");
        var consumer = Combine(folder, "consumer");
        CopyClosure(source, producer, manifest);
        CopyClosure(source, consumer, manifest);
        var cache = CreateDir(folder, "http-cache");
        ProcessStartInfo Pinned(ProcessStartInfo info)
        {
            info.Environment["USE_BAZEL_VERSION"] = Version;
            info.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "false";
            info.Environment["MSBUILDUSESERVER"] = "0";
            return info;
        }
        var version = Combine(folder, "version.log");
        Run(Pinned(Start(source, bazel, "--version")), version, timeout: 120);
        Require(File.ReadLines(version).Contains("bazel " + Version), "Expected Bazel " + Version);
        var phases = new JsonObject();
        var report = new JsonObject
        {
            ["scope"] = "same-host native Linux x64", ["rulesRevision"] = revision, ["bazel"] = Version, ["source"] = source,
            ["phases"] = phases, ["inputFileCount"] = manifest.Count(p => p.Value!["sha256"] != null),
            ["http"] = new JsonObject(), ["getPayloadBytes"] = new JsonObject(), ["recoverMisses"] = new JsonArray(),
        };
        void Save()
        {
            var file = Combine(folder, "report.json");
            Write(file + ".tmp", report);
            File.Move(file + ".tmp", file, true);
        }
        List<JsonObject> Invoke(string name, string action, string[] targets, params string[] flags)
        {
            var seed = name == "seed";
            var workspace = seed ? producer : consumer;
            var output = Combine(folder, seed ? "seed-base" : "consumer-base");
            var log = Combine(folder, name + ".execution.json");
            var info = Pinned(Start(workspace, "python3", [
                Combine(Upstream, "runtime_http_recovery.py"), "--cache-phase", cache, name, timeout.ToString(), Combine(folder, name + ".log"),
                bazel, "--batch", "--host_jvm_args=-Xmx1024m", "--output_base=" + output, "--output_user_root=" + output + "-user",
                "--ignore_all_rc_files", action, .. targets, "--override_module=rules_msbuild=" + rules,
                "--jobs=1", "--strategy=MSBuildGraph=linux-sandbox", "--disk_cache=", "--remote_cache=", "--remote_cache_async=false",
                "--execution_log_json_file=" + log, .. flags,
            ]));
            if (options.Get("--repository-cache") is string repository) info.ArgumentList.Add("--repository_cache=" + Absolute(repository));
            if (options.Get("--distdir") is string distdir) info.ArgumentList.Add("--distdir=" + Absolute(distdir));
            Save();
            var watch = Stopwatch.StartNew();
            var response = JsonNode.Parse(Output(info))!.AsObject();
            var phase = new JsonObject
            {
                ["command"] = response["command"]!.DeepClone(), ["wallSeconds"] = watch.Elapsed.TotalSeconds,
                ["exitCode"] = response["exitCode"]!.DeepClone(),
            };
            phases[name] = phase;
            foreach (var field in new[] { "http", "getPayloadBytes" })
                foreach (var (key, value) in response[field]!.AsObject()) report[field]![key] = value!.DeepClone();
            foreach (var miss in response.Strings("recoverMisses")) report["recoverMisses"]!.AsArray().Add(miss);
            Save();
            Require(report["recoverMisses"]!.AsArray().Count == 0, "Recovery cache miss");
            Require(seed || (int)response["uploads"]! == 0, "Consumer attempted to modify cache");
            Require((int)response["exitCode"]! == 0, "Bazel failed: " + name);
            var rows = RecoveryTools.ExecutionLog(log, [], ["mnemonic", "cacheHit", "runner", "targetLabel", "actualOutputs", "commandArgs"]).ToList();
            phase["spawns"] = JsonSerializer.SerializeToNode(rows.Select(row => new
            {
                mnemonic = row["mnemonic"], cacheHit = row["cacheHit"], runner = row["runner"], targetLabel = row["targetLabel"],
            }));
            Save();
            return rows;
        }

        try
        {
            var seeded = Invoke("seed", "test", ["//:app_test", "//:runtime_test", "//:runtime_package"],
                "--noremote_accept_cached", "--nocache_test_results", "--test_output=all");
            foreach (var key in new[] { "RuntimeNative", "MSBuildGraph" })
                Require(seeded.Any(row => row.Text("mnemonic") == key && !row.Flag("cacheHit")), "No executed producer: " + key);
            var expected = RuntimeLayout(producer);
            report["producer"] = expected;
            Require(!File.Exists(Combine(folder, "seed-base/server/server.pid.txt")) &&
                JsonNode.DeepEquals(Tree(producer, inputs: true), manifest), "Producer is running or modified its inputs");
            var inventory = Tree(cache);
            var recovered = Invoke("recover", "build", ["//:app", "//:runtime_package"],
                "--remote_upload_local_results=false", "--remote_download_outputs=all");
            report["recoveryActions"] = VerifyRecovery(recovered, seeded, producer, consumer);
            Require(JsonNode.DeepEquals(RuntimeLayout(consumer), expected) && JsonNode.DeepEquals(Tree(consumer, inputs: true), manifest),
                "Recovered output or input parity differs");
            var tested = Invoke("forced-tests", "test", ["//:app_test", "//:runtime_test"],
                "--remote_upload_local_results=false", "--nocache_test_results", "--test_output=all", "--remote_download_outputs=all");
            var shells = tested.Where(row => row.Text("mnemonic") == "TestRunner" && !row.Flag("cacheHit") &&
                row.Strings("commandArgs").FirstOrDefault()?.EndsWith("/test-setup.sh", StringComparison.Ordinal) == true);
            Require(shells.Select(row => row.Text("targetLabel")).ToHashSet().SetEquals(["//:app_test", "//:runtime_test"]),
                "Both product tests must actually execute");
            var local = tested.Where(row => row.Text("mnemonic") != "TestRunner" && !row.Flag("cacheHit")).ToList();
            if (local.Count > 0) report["forcedPreparation"] = VerifyRecovery([.. recovered.Where(RemoteHit), .. local], seeded, producer, consumer);
            Require(JsonNode.DeepEquals(Tree(cache), inventory), "Read-only consumer modified the cache");
            report["passed"] = true;
        }
        catch (Exception error)
        {
            report["passed"] = false;
            report["error"] = error.ToString();
            throw;
        }
        finally { Save(); }
    }
}
