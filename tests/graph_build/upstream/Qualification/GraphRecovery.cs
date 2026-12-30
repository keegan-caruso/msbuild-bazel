using System.Globalization;

internal static partial class Program
{
    sealed class Edits : IDisposable
    {
        readonly JsonObject mutation;
        readonly Dictionary<string, List<SavedFile>> files = [];
        public Edits(JsonObject mutation, params string[] roots)
        {
            this.mutation = mutation;
            foreach (var key in new[] { "implementation", "reference" })
            {
                var sources = roots.Select(root => new SavedFile(LocalFile(root, mutation.Text(key)))).ToList();
                Require(sources.All(s => s.Bytes.SequenceEqual(sources[0].Bytes)), "Raw and graph sources differ");
                files.Add(key, sources);
            }
        }

        public void Restore()
        {
            foreach (var file in files.Values.SelectMany(list => list)) file.RestoreIfChanged();
        }
        public void Dispose() => Restore();

        void Insert(string key, string anchorName, string addition)
        {
            var anchor = mutation.Text(anchorName);
            foreach (var file in files[key])
                file.Edit(ReplaceOne(file.Text, anchor, anchor + addition));
        }

        public void Body(string token) =>
            Insert("implementation", "bodyAnchor", "\n            GC.KeepAlive(\"" + token + "\");");

        public void Api(string name, int value)
        {
            var declaration = $"\n        /// <summary>Qualification edit control.</summary>\n        public const int {name} = {value};";
            foreach (var key in files.Keys) Insert(key, key + "Anchor", declaration);
        }

        public void Fail(string message)
        {
            var source = files["implementation"][0];
            source.Edit(source.Text + "\n" + message + "\n");
        }

        public void Verify(JsonObject baseline, JsonObject files, string kind)
        {
            bool Same(string name)
            {
                var path = mutation.Text(name);
                Require(files.ContainsKey(path) && baseline.ContainsKey(path), "Missing output: " + path);
                return JsonNode.DeepEquals(files[path], baseline[path]);
            }
            Require(!Same("implDll") && Same("refDll") == (kind == "body"), "Unexpected implementation/reference change: " + kind);
        }
    }

    const string TrimTool = "/usr/sbin/fstrim";

    static bool TrimBetweenRows(Options args)
    {
        if (!args.Has("--trim-between-rows")) return false;
        if (File.Exists(TrimTool)) return true;
        Console.Error.WriteLine($"Skipping --trim-between-rows because {TrimTool} is unavailable");
        return false;
    }

    static void Trim(bool enabled)
    {
        if (enabled) Output(Start(Repo, TrimTool, "/"));
    }

    static void CheckSpace(Options args, bool trimOnRetry = false)
    {
        if (args.Get("--host-space-path") is not string path) return;
        var drive = Drive(Absolute(path));
        const long Minimum = 4L << 30;
        if (trimOnRetry && drive.AvailableFreeSpace < Minimum)
        {
            Trim(trimOnRetry);
            for (int i = 0; i < 5 && drive.AvailableFreeSpace < Minimum; ++i) Thread.Sleep(1000);
        }
        Require(drive.AvailableFreeSpace >= Minimum, "Insufficient host disk headroom; preserve reports and reclaim disposable results");
    }

    static void VerifyReport(JsonObject contract, JsonObject report)
    {
        var restore = contract["Restore"] is JsonObject { Count: > 0 };
        Require((int)report["evaluatedProjects"]! == Nodes(contract).Count() && (bool)report["preparedRestore"]! == restore &&
                (bool)report["readOnlyPreparedPackages"]! == restore, "Graph project count or prepared Restore mismatch");
    }

    static void Qualify(Options options)
    {
        var args = options.Arguments(2);
        var root = Absolute(args[0]);
        var results = Absolute(args[1]);
        var output = Absolute(options["--output-base"]);
        Require((options.Get("--versions") ?? Version) == Version, "Only Bazel " + Version + " is supported");
        LinuxArm64();
        Fresh(results);
        Directory.CreateDirectory(results);
        var contract = Read(Combine(root, GraphContract));
        var artifact = Combine(root, "bazel-bin/graph.graph");
        using var edit = new GraphEdit(root, "force-rebuild.txt");
        List<object> rows = [];
        JsonObject? baseline = null;
        string Base(string strategy) => Combine(output, Version + "-" + strategy);
        try
        {
            foreach (var phase in new[] { "seed", "rebuild", "native" })
            {
                string label = phase + "-" + Version;
                var strategy = phase == "native" ? "linux-sandbox" : "primary";
                edit.Mark(label);
                var command = Bazel(root, ["--output_base=" + Base(strategy), "build", "//:graph", "--jobs=4",
                    "--spawn_strategy=linux-sandbox", "--disk_cache=", "--remote_cache="], Version);
                Run(command, Combine(results, label + ".log"));
                var report = Read(Combine(artifact, "report.json"));
                VerifyReport(contract, report);
                var outputs = Products.Capture(Combine(artifact, "workspace"), contract, compiledOnly: false);
                Require(outputs.Count > 0, "Missing graph outputs");
                rows.Add(new { @case = label, version = Version, strategy, evaluatedProjects = report["evaluatedProjects"], files = outputs.Count });
                Write(Combine(results, "summary.json"), rows);
                Write(Combine(results, label + ".json"), new { report, outputs });
                Console.WriteLine(JsonSerializer.Serialize(rows[^1]));
                baseline ??= outputs;
                Require(JsonNode.DeepEquals(baseline, outputs), "Independent graph outputs differ: " + label);
            }
        }
        finally
        {
            foreach (var strategy in new[] { "primary", "linux-sandbox" })
                if (Directory.Exists(Base(strategy))) Run(Bazel(root, ["--output_base=" + Base(strategy), "shutdown"], Version), null);
        }
        Console.WriteLine("PASS: complete rebuild and exact files/bytes/modes on supported versions");
    }

    static void CompleteRemote(Options options)
    {
        var args = options.Arguments(2);
        var root = Absolute(args[0]);
        var results = Absolute(args[1]);
        var output = Absolute(options["--output-base"]);
        var current = output;
        var phase = options["--phase"];
        var consumer = phase == "consumer";
        var trimBetweenRows = TrimBetweenRows(options);
        Require(phase is "producer" or "consumer" && consumer == options.Has("--seed-evidence") &&
                (consumer || !options.Has("--edits")), "Only the consumer requires seed evidence and accepts edits");
        LinuxArm64();
        Fresh(output);
        Fresh(results);
        Separate(root, results);
        Separate(root, output);
        Separate(results, output);
        var contract = Read(Combine(root, GraphContract));
        Require(contract["Restore"] is JsonObject { Count: > 0 }, "Qualification requires prepared Restore");
        var configuredNodes = Nodes(contract).Count();
        var compilationNodes = Nodes(contract).Count(node => Compiled(node.Node));
        var seed = consumer ? Read(options["--seed-evidence"]) : null;
        if (seed != null) CheckSeed(root, seed);
        var token = Guid.NewGuid().ToString("N");
        var mutation = options.Has("--edits") ? Read(Combine(Upstream, "runtime_source_host_edit.json")) : null;
        if (mutation != null) Require(compilationNodes == (int)mutation["compiled"]! &&
            JsonNode.DeepEquals(contract["Entries"], mutation["entries"]), "Edit scope differs");
        using var edits = mutation == null ? null : new Edits(mutation, root);
        List<string> flags = ["--jobs=1", "--strategy=MSBuildGraph=linux-sandbox", "--spawn_strategy=linux-sandbox",
            "--disk_cache=", "--remote_cache=" + options["--cache-url"], "--remote_cache_async=false", "--remote_download_outputs=all",
            "--noshow_progress", "--remote_upload_local_results=" + (consumer ? "false" : "true")];
        if (Env("RULES_MSBUILD_TEST_REPOSITORY_CACHE") is string cache) flags.Add("--repository_cache=" + cache);
        Directory.CreateDirectory(results);
        using var edit = new GraphEdit(root, "complete-cache-request.txt");
        edit.Mark("complete-cache-seed");
        List<JsonObject> rows = [];
        ProcessStartInfo Command(params string[] arguments)
        {
            var info = Bazel(root, ["--output_base=" + current, .. arguments], Version);
            return info;
        }
        double Invoke(string label, params string[] arguments)
        {
            CheckSpace(options);
            var timer = Stopwatch.StartNew();
            Run(Command(arguments), Combine(results, label + ".log"));
            return timer.Elapsed.TotalSeconds;
        }
        void Bootstrap(string label)
        {
            if (label != "initial")
            {
                Invoke(label + "-clean", "clean", "--expunge");
                Trim(trimBetweenRows);
                current = output + "-" + label;
                Fresh(current);
            }
            var seconds = Invoke(label + "-bootstrap", ["build", "//:packages", "//:graph_runner", .. flags]);
            Write(Combine(results, label + "-acquisition.json"), new
            {
                seconds, scope = "declared SDK/package acquisition and runner bootstrap; excludes Restore and graph execution",
            });
            Trim(trimBetweenRows);
        }

        void Build(string label, bool whole = false, bool profile = false, string? kind = null)
        {
            var path = Combine(results, label);
            var log = path + ".execution.json";
            string[] diagnostics = profile ? ["--profile=" + path + ".profile.gz"] : [];
            var seconds = Invoke(label, ["build", "//:graph", .. flags, "--execution_log_json_file=" + log, .. diagnostics]);
            var actions = RecoveryTools.GraphActions(log, "MSBuildGraphRestore", "MSBuildGraph").ToList();
            var graph = actions.Single(r => r.Text("mnemonic") == "MSBuildGraph");
            var restore = actions.Where(r => r.Text("mnemonic") == "MSBuildGraphRestore").ToList();
            Require(restore.Count == 1 || restore.Count == 0 && (kind != null || label == "post-edit-recovery"), "Unexpected Restore count");
            var artifact = Combine(root, "bazel-bin/graph.graph");
            var report = Read(Combine(artifact, "report.json"));
            var files = Products.Capture(Combine(artifact, "workspace"), contract, compiledOnly: false);
            VerifyReport(contract, report);
            if (seed != null)
            {
                var original = seed["files"]!.AsObject();
                if (kind != null)
                {
                    Require(files.Count == original.Count, "Unexpected output count");
                    edits!.Verify(original, files, kind);
                }
                else Require(JsonNode.DeepEquals(original, files), "Independent product bytes/modes differ");
                Require(restore.All(RemoteHit) && graph.Flag("cacheHit") == whole &&
                    (whole ? RemoteHit(graph) && JsonNode.DeepEquals(report, seed["report"]) : graph.Text("runner") == "linux-sandbox"),
                    "Unexpected recovery provenance");
            }
            else Require(!restore[0].Flag("cacheHit") && !graph.Flag("cacheHit"), "Producer actions must execute");
            var phases = actions.ToDictionary(row => row.Text("mnemonic"), row => new
            {
                cacheHit = row.Flag("cacheHit"), runner = row.Text("runner"),
                seconds = row["metrics"]?["totalTime"] is JsonNode time ?
                    double.Parse(time.ToString().TrimEnd('s'), CultureInfo.InvariantCulture) : (double?)null,
                metrics = row["metrics"] ?? new JsonObject(),
            });
            var record = JsonSerializer.SerializeToNode(new
            {
                @case = label, seconds, profiled = profile, machine = Dns.GetHostName(), workspace = root,
                configuredNodes, compilationNodes, files, report, phases, contractSha256 = Digest(Combine(root, GraphContract)),
                reportIsCached = whole, scope = "Restore plus graph recovery; acquisition separately reported; no runtime suite/RBE claim",
            })!.AsObject();
            if (kind != null) record["editToken"] = token;
            Write(path + ".json", record);
            record.Remove("files");
            record.Remove("report");
            rows.Add(record);
            Write(Combine(results, "summary.json"), rows);
            Console.WriteLine(record.ToJsonString());
            Trim(trimBetweenRows);
        }

        try
        {
            Bootstrap("initial");
            if (consumer)
            {
                Build("whole-action-recovery", whole: true);
                Bootstrap("graph-rebuild");
                edit.Mark("force-graph-rebuild");
                Build("graph-rebuild");
                if (edits != null)
                {
                    edits.Body("independent-body-" + token);
                    Build("body", kind: "body");
                    edits.Api("VerificationProbe", 100000 + Convert.ToInt32(token[..7], 16));
                    Build("api", kind: "api");
                    edits.Restore();
                    edits.Fail("#error IndependentRecoveryFailure");
                    var log = Combine(results, "failure.log");
                    int code = Run(Command(["build", "//:graph", .. flags]), log, check: false);
                    var text = File.ReadAllText(log);
                    Require(code != 0 && text.Contains("error CS1029") && text.Contains("IndependentRecoveryFailure"), "Expected compiler failure");
                    edits.Body("independent-failure-" + token);
                    Build("failure-recovery", kind: "body");
                    edits.Restore();
                    edit.Mark("post-edit-recovery");
                    Build("post-edit-recovery");
                }
                if (options.Has("--diagnostics"))
                {
                    Bootstrap("diagnostic");
                    edit.Mark("diagnostic-graph-rebuild");
                    Build("graph-rebuild-diagnostic", profile: true);
                }
            }
            else Build("seed");
            Console.WriteLine("PASS: independent complete-cache " + phase);
        }
        finally { Run(Command("shutdown"), null, check: false); }
    }
}
