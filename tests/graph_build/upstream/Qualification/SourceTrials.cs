using System.IO.Compression;

internal static partial class Program
{
    const string Probe = """
        var q10Options = new System.IO.Pipelines.PipeOptions(pauseWriterThreshold: 1048576, resumeWriterThreshold: 524288);
        if (q10Options.PauseWriterThreshold != 1048576 || q10Options.ResumeWriterThreshold != 524288) throw new InvalidOperationException("Pipelines option probe failed");
        Console.WriteLine("PIPELINES_PROBE=1048576/524288");
        Console.WriteLine("PIPELINES_SHA256=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(System.IO.Pipelines.PipeOptions).Assembly.Location))));
        """;

    static readonly string[] EvidenceFiles = ["runtime.json", "runtime.launcher.log", "runtime.runtime-only.log", "runtime.package.log"];

    static string EvidencePath(JsonNode entry)
    {
        var uri = new Uri(entry.Text("uri"), UriKind.Absolute);
        Require(uri.IsFile && uri.Host is "" or "localhost" && uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "" &&
                !Uri.UnescapeDataString(uri.OriginalString).Split('/', '\\').Contains(".."), "Expected a local file URI");
        var path = uri.LocalPath;
        Require(IsPathFullyQualified(path) && File.Exists(path) && new FileInfo(path).LinkTarget == null, "Invalid proof file: " + path);
        return path;
    }

    static (JsonObject Proof, Dictionary<string, string> Logs) RuntimeProof(IEnumerable<JsonObject> records, string destination)
    {
        var events = records.Where(r => (string?)r["id"]?["testResult"]?["label"] == "//:runtime_test").ToArray();
        Require(events.Length == 1, "Expected one runtime result");
        var outputs = events[0]["testResult"]!["testActionOutput"]!.AsArray().Cast<JsonNode>();
        var archives = outputs.Where(o => o.Text("name").EndsWith("outputs.zip", StringComparison.Ordinal)).ToArray();
        var direct = outputs.Where(o => EvidenceFiles.Any(file => o.Text("name") == "test.outputs/" + file)).ToArray();
        Dictionary<string, string> contents = [];
        if (archives.Length > 0)
        {
            Require(archives.Length == 1 && direct.Length == 0, "Ambiguous runtime outputs");
            using var zip = ZipFile.OpenRead(EvidencePath(archives[0]));
            foreach (var file in EvidenceFiles)
            {
                var entries = zip.Entries.Where(e => e.Name == file).ToArray();
                Require(entries.Length == 1 && !entries[0].FullName.Split('/', '\\').Contains(".."), "Invalid archive entry: " + file);
                using var stream = new StreamReader(entries[0].Open(), Utf8);
                contents.Add(file, stream.ReadToEnd());
            }
        }
        else
        {
            Require(direct.Length == EvidenceFiles.Length, "Missing or duplicate evidence");
            string? parent = null;
            foreach (var output in direct)
            {
                var path = EvidencePath(output);
                var file = GetFileName(path);
                parent ??= GetDirectoryName(path)!;
                Require(output.Text("name") == "test.outputs/" + file && GetDirectoryName(path) == parent &&
                        GetFileName(parent) == "test.outputs" && new DirectoryInfo(parent).LinkTarget == null &&
                        !contents.ContainsKey(file), "Invalid runtime evidence: " + file);
                contents.Add(file, File.ReadAllText(path, Utf8));
            }
        }
        var proof = JsonNode.Parse(contents["runtime.json"])!.AsObject();
        contents.Remove("runtime.json");
        Write(destination, proof);
        Require((int)proof["managed"]! > 0 && (int)proof["native"]! > 0 && proof.Flag("runtimeOnlyExecution") && proof.Flag("packageVerified"),
            "Incomplete runtime proof");
        return (proof, contents);
    }

    static void SourceTrials(ParsedOptions args)
    {
        var paths = args.Arguments(4).Select(Absolute).ToArray();
        var (rules, root, outputBase, results) = (paths[0], paths[1], paths[2], paths[3]);
        LinuxArm64();
        RequireFresh(outputBase);
        RequireFresh(results);
        Separate(root, outputBase);
        Separate(root, results);
        Separate(outputBase, results);
        var manifest = Combine(root, "recovery-inputs.json");
        Require(File.Exists(manifest) && !Directory.EnumerateFileSystemEntries(root, "bazel-*").Any(), "Use a fresh, input-only closure");
        var closure = Read(manifest);
        var mutation = Read(Combine(rules, "tests/graph_build/upstream/runtime_loaded_common_edit.json"));
        var implementation = mutation.Text("implementation");
        var reference = mutation.Text("reference");
        var contract = Read(Combine(root, GraphContract));
        var mappings = args["--expected-mappings-sha256"];
        var revision = args["--revision"];
        Require(Digest(args["--qualification-mappings"]) == mappings && contract.Text("SdkVersion") == RuntimePins.SdkVersion, "Unverified mappings or SDK");
        var outputs = Nodes(contract).Where(n => Compiled(n.Node)).ToList();
        var owners = outputs.Where(n => n.Node.Strings("Inputs").Contains(implementation)).ToArray();
        Require(owners.Length > 0 && owners.All(n => n.Project == "src/libraries/System.IO.Pipelines/src/System.IO.Pipelines.csproj") &&
                contract["DefinitionDigests"]?[implementation] == null && !contract.Strings("SharedInputs").Contains(implementation) &&
                Nodes(contract).Any(n => n.Node.Strings("Inputs").Contains(reference)), "Unexpected implementation or reference ownership");
        var oracle = Read(args["--oracle"]);
        var originals = new[] { implementation, reference }.ToDictionary(name => name, name =>
        {
            var path = LocalFile(root, name);
            Require(Digest(path) == closure[name]!.Text("sha256"), "Input closure changed: " + name);
            return File.ReadAllBytes(path);
        });
        var app = new SavedFile(LocalFile(root, "app/Program.cs"));
        var source = new SavedFile(Combine(root, implementation));
        var token = Guid.NewGuid().ToString("N");
        var endpoint = Env("RULES_MSBUILD_BAZEL_CACHE_URL") ?? throw new ArgumentException("Missing remote cache URL");
        ProcessStartInfo Command(params string[] arguments)
        {
            var info = Bazel(root, ["--nosystem_rc", "--nohome_rc", "--noworkspace_rc", "--output_base=" + outputBase, .. arguments], Version);
            info.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "false";
            info.Environment["MSBUILDUSESERVER"] = "0";
            return info;
        }
        Directory.CreateDirectory(results);
        List<object> rows = [];
        HashSet<string> seen = [];
        string? baselineReference = null;
        var series = Stopwatch.StartNew();
        void Invoke(string label, int limit)
        {
            var name = Combine(results, label);
            var info = Command("test", "//:app_test", "//:runtime_test", "//:runtime_package", "--jobs=1", "--local_test_jobs=1",
                "--strategy=MSBuildGraph=linux-sandbox", "--disk_cache=", "--remote_cache=" + endpoint, "--remote_cache_async=false",
                "--remote_max_connections=8", "--remote_timeout=60s", "--remote_upload_local_results=false", "--remote_download_outputs=all",
                "--nocache_test_results", "--test_output=errors", "--build_event_json_file=" + name + ".bep",
                "--execution_log_json_file=" + name + ".execution.json");
            var timer = Stopwatch.StartNew();
            var memory = new GuestSampler(name, root, .5);
            using (memory) Run(info, name + ".log", timeout: Math.Min(limit, Math.Max(1, 3900 - series.Elapsed.TotalSeconds)));
            var seconds = timer.Elapsed.TotalSeconds;
            var events = File.ReadLines(name + ".bep").Select(line => JsonNode.Parse(line)!.AsObject()).ToList();
            var tests = events.Select(r => r["testResult"]).OfType<JsonObject>().ToList();
            Require(tests.Count == 2 && tests.All(t => t.Text("status") == "PASSED" && !t.Flag("cachedLocally") &&
                t["executionInfo"]?.Flag("cachedRemotely") != true), "Expected two freshly executed tests");
            var actions = ExecutionLogs.GraphActions(name + ".execution.json", "MSBuildGraph", "MSBuildGraphRestore", "RuntimeNative",
                "RuntimeNativeVersions", "MSBuildSyncPrepare").ToList();
            var graph = actions.Single(r => r.Text("mnemonic") == "MSBuildGraph" && r.Strings("listedOutputs").Any(p => p.Contains("/graph.graph")));
            Require(!graph.Flag("cacheHit") && graph.Text("runner") == "linux-sandbox" &&
                !actions.Any(r => r.Text("mnemonic") == "MSBuildSyncPrepare") &&
                actions.Where(r => r.Text("mnemonic") is "RuntimeNative" or "RuntimeNativeVersions").All(r => r.Flag("cacheHit")),
                "Expected fresh sandboxed graph and cached native inputs");
            var artifact = Combine(root, "bazel-bin/graph.graph");
            var evaluatedProjects = (int)Read(Combine(artifact, "report.json"))["evaluatedProjects"]!;
            Require(evaluatedProjects >= outputs.Count, "Incomplete graph");
            var (proof, logs) = RuntimeProof(events, name + ".runtime.json");
            foreach (var key in new[] { "managed", "native" })
                Require(JsonNode.DeepEquals(proof[key], oracle[key]), "Oracle count differs: " + key);
            var impl = Digest(Combine(artifact, "workspace", mutation.Text("implDll")));
            var api = Digest(Combine(artifact, "workspace", mutation.Text("refDll")));
            const string dll = "System.IO.Pipelines.dll";
            var hashes = proof["binaryHashes"]!.AsObject();
            Require(seen.Add(impl) && (string?)hashes.First(p => p.Key.EndsWith("/" + dll, StringComparison.Ordinal)).Value == impl &&
                proof.Strings("loadedSourceComponents").Contains(dll) && proof.Strings("runtimeOnlyLoadedSourceComponents").Contains(dll),
                "Expected a new Pipelines implementation loaded by both hosts");
            Require(logs.Values.All(t => t.Contains("PIPELINES_PROBE=1048576/524288") && t.Contains("PIPELINES_SHA256=" + impl.ToUpperInvariant())),
                "Missing constructor or SHA probe");
            if (baselineReference == null)
            {
                baselineReference = api;
                Require(JsonNode.DeepEquals(hashes, oracle["binaryHashes"]), "Baseline differs from oracle");
            }
            else
            {
                Require(api == baselineReference, "Reference changed after body edit");
                foreach (var (key, expected) in oracle["binaryHashes"]!.AsObject())
                    if (!key.EndsWith(".dll", StringComparison.Ordinal) || key.EndsWith("/System.Private.CoreLib.dll", StringComparison.Ordinal))
                        Require(JsonNode.DeepEquals(hashes[key], expected), "Unexpected binary change: " + key);
            }
            rows.Add(new
            {
                @case = label, seconds, evaluatedProjects, configuredCompilationNodes = outputs.Count, ownerVariants = owners.Length,
                implementationSha256 = impl, referenceSha256 = api, testsExecuted = 2, memory = memory.Summary(),
                peakWholeGuestFilesystemUsedBytes = memory.PeakUsed, allocatedOwnedWorkspaceAndOutputBaseBytes = Allocated(root, outputBase),
                sourceAction = new[] { graph }, restoreActions = actions.Where(r => r.Text("mnemonic") == "MSBuildGraphRestore"),
            });
            Write(Combine(results, "summary.json"), new
            {
                revision, rows, sdkVersion = contract.Text("SdkVersion"), bazelVersion = Version, machine = "aarch64",
                onlineCpus = Directory.EnumerateDirectories("/sys/devices/system/cpu", "cpu*").Count(p => int.TryParse(GetFileName(p)[3..], out _)),
                policy = new { projectCacheReadOnly = true, bazelUploads = false, jobs = 1, localTestJobs = 1, remoteMaxConnections = 8,
                    remoteTimeoutSeconds = 60, baselineLimitSeconds = 2400, cycleLimitSeconds = 300, totalLimitSeconds = 3900 },
                contractSha256 = Digest(Combine(root, GraphContract)), qualificationMappingsSha256 = mappings, inputClosureSha256 = Digest(manifest),
                scope = "one separately reported baseline; five source body edits with native/CoreLib unchanged; instrumented private fixture, no API/native rebuild or raw speedup claim",
            });
            Console.WriteLine(JsonSerializer.Serialize(new { @case = label, seconds, evaluatedProjects, implementationSha256 = impl }));
        }

        using var edit = new GraphEdit(root, "q10-baseline-marker.txt");
        try
        {
            edit.Mark(token);
            app.Edit(ReplaceOne(app.Text, "var message = ", Probe + "\nvar message = "));
            Invoke("baseline", 2400);
            for (int i = 0; i < 5; i++)
            {
                var change = RecoveryTools.EditedSources(originals, mutation, "body", token + "-" + i);
                Require(change.Count == 1 && !change[implementation].SequenceEqual(originals[implementation]), "Invalid body edit");
                source.Replace(change[implementation]);
                Invoke("body-" + i, 300);
            }
            Console.WriteLine("PASS: five bounded source Pipelines body edits, real constructor/product tests, unchanged native/CoreLib");
        }
        finally
        {
            source.Restore();
            app.Restore();
            Run(Command("shutdown"), null, check: false, timeout: 30);
        }
    }
}
