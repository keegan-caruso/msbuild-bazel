using System.Security.Cryptography;

internal static partial class Program
{
    static void Benchmark(Options options)
    {
        var args = options.Arguments(2);
        var root = Absolute(args[0]);
        var results = Absolute(args[1]);
        var outputBase = Absolute(options["--output-base"]);
        var qualified = options.Has("--qualified-raw-results");
        var continuation = options.Has("--continue-api-from");
        var warm = qualified || continuation;
        var trimBetweenRows = TrimBetweenRows(options);
        var slice = options.Get("--slice") ?? "pipelines-tests";
        var samples = int.Parse(options.Get("--samples") ?? "3");
        var memoryGiB = int.Parse(options.Get("--memory-gib") ?? "8");
        var cold = options.Has("--cold-build");
        var diagnostics = options.Has("--diagnostics");
        var diagnosticsOnly = options.Has("--diagnostics-only");
        var bodyOnly = options.Has("--body-only");
        LinuxArm64();
        Separate(root, results);
        Fresh(results);
        Require(samples > 0 && memoryGiB > 0, "Positive samples and memory required");
        Require(Directory.Exists(outputBase) == warm, "Use a fresh base, or retain it with a qualified warm baseline");
        var contract = Read(Combine(root, GraphContract));
        var mutation = Scenario(contract, slice, options.Get("--edit-case"));
        var compiled = (int)mutation["compiled"]!;
        var nodes = Nodes(contract).Count();
        var restore = contract["Restore"] is JsonObject { Count: > 0 };
        var entries = Entries(contract);
        var setup = PrepareBaseline(options, root, results, contract, mutation, slice, samples, memoryGiB);
        var raw = setup.Raw;
        var host = new RawBuild(raw, Directory.CreateDirectory(Combine(results, "raw-scratch")).FullName, contract);
        var artifact = Combine(root, "bazel-bin/graph.graph");
        var generated = new SavedFile(Combine(root, Generated));
        var build = new SavedFile(Combine(root, "BUILD.bazel"));
        using var edits = new Edits(mutation, root, raw);
        var nonce = Combine(root, "force-recovery.txt");
        Fresh(nonce);
        var token = Guid.NewGuid().ToString("N");
        var apiValue = 100000 + Convert.ToInt32(Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(token)))[..6], 16);
        var harnessSha256 = Digest(typeof(Program).Assembly.Location);
        var references = options.Get("--reference-bindings") is string file ? Digest(file) : null;
        var original = File.Exists(host.ConfigPath) ? new SavedFile(host.ConfigPath) : null;
        Dictionary<string, object> memorySamples = [];
        List<JsonObject> rows = [];
        object? modes = null;
        JsonObject? baseline = null;
        ProcessStartInfo GraphCommand(string? bep = null, bool bootstrap = false)
        {
            string[] targets = bootstrap ? ["//:packages", "//:graph_runner"] : ["//:graph"];
            var info = Bazel(root, ["--output_base=" + outputBase, "build", .. targets, "--jobs=4",
                "--strategy=MSBuildGraph=linux-sandbox", "--spawn_strategy=linux-sandbox", "--disk_cache=", "--remote_cache=", "--noshow_progress"], Version);
            if (bep != null) info.ArgumentList.Add("--build_event_json_file=" + bep);
            return info;
        }
        double Execute(ProcessStartInfo info, string label, bool fail = false)
        {
            CheckSpace(options, trimBetweenRows);
            EnvironmentFor(info, raw);
            var log = Combine(results, label + ".log");
            var timer = Stopwatch.StartNew();
            var sampler = new GuestSampler(null);
            int code;
            using (sampler)
            {
                code = Run(info, log, check: false);
                timer.Stop();
            }
            memorySamples[label] = sampler.BenchmarkSummary();
            Write(Combine(results, "memory-samples.json"), memorySamples);
            Require((code != 0) == fail, $"Unexpected process status {code}, see {log}");
            return timer.Elapsed.TotalSeconds;
        }
        (double Seconds, JsonObject Report) Graph(string label, bool? expected = true, bool trace = false)
        {
            var path = Combine(results, label + ".bep");
            var command = GraphCommand(path);
            if (trace) command.ArgumentList.Add("--profile=" + Combine(results, label + ".profile.gz"));
            var seconds = Execute(command, label);
            var metrics = File.ReadLines(path).Select(line => JsonNode.Parse(line)!["buildMetrics"]).First(m => m != null);
            ValidateActions(label, metrics!["actionSummary"]!, expected, restore);
            var report = Read(Combine(artifact, "report.json"));
            Require((int)report["evaluatedProjects"]! == nodes, "Graph count: " + label);
            return (seconds, report);
        }
        JsonObject Compare()
        {
            var graph = Products.Capture(Combine(artifact, "workspace"), contract);
            var control = Products.Capture(raw, contract);
            modes = ModeCounts(graph, control);
            var differences = Differences(graph, control);
            if (differences.Count > 0) Write(Combine(results, "differences.json"), differences);
            Require(graph.Count > 0 && differences.Count == 0, "DLL/PDB/resource parity failed; see differences.json");
            return graph;
        }
        void Record(object data)
        {
            var row = JsonSerializer.SerializeToNode(data)!.AsObject();
            row["observedFileModes"] = JsonSerializer.SerializeToNode(modes);
            rows.Add(row);
            Write(Combine(results, "summary.json"), new
            {
                platform = "linux-arm64", cpus = 4, memoryGiB, msbuildNodes = 4, graphProjects = compiled,
                sdkVersion = contract.Text("SdkVersion"), bazelVersion = Version, slice, entries,
                rawWorkspace = raw, rawSdk = Sdk, harnessSha256, packageExpansionSeconds = setup.Expansion,
                continuation = setup.Continuation, qualifiedWarmBaseline = setup.Qualified, editCase = options.Get("--edit-case") ?? "pipelines",
                referenceBindingsSha256 = references, bodyOnly, trimBetweenRows, memorySamples, rows,
            });
            Console.WriteLine(JsonSerializer.Serialize(row.Where(p => p.Key is not ("runner" or "rawCompilerCalls" or "graphCompilerCalls"))
                .ToDictionary()));
            Trim(trimBetweenRows);
        }

        void InstrumentBuild()
        {
            var text = generated.Text;
            if (diagnostics && restore)
            {
                const string start = "    msbuild_graph(\n";
                var parts = text.Split(start);
                text = ReplaceOne(parts[0], "        debug_binlog = debug_binlog,", "        debug_binlog = False,") + start + parts[1];
            }
            generated.Edit(Instrument(text, GetFileName(nonce)));
        }
        JsonObject Seed()
        {
            double? bootstrap = null;
            double restoreSeconds = 0;
            if (cold) bootstrap = Execute(GraphCommand(bootstrap: true), "graph-bootstrap");
            // A copied continuation still has the prior absolute paths in NuGet assets and imports.
            if (!qualified)
            {
                for (int i = 0; i < entries.Length; ++i)
                    restoreSeconds += Execute(host.Restore(entries[i], true, relocated: continuation), "raw-restore-" + i);
            }
            if (!warm && entries.Length > 1)
            {
                var driver = Combine(results, "raw-driver");
                Execute(Driver(driver, results), "raw-driver-build");
                CopyTree(Combine(driver, "bin/Release/net11.0"), Combine(raw, ".qualification"));
            }
            var rawSeconds = Execute(host.Build(), warm ? "continued-raw-baseline" : "raw-seed");
            if (warm)
            {
                InstrumentBuild();
                File.WriteAllText(nonce, token + "-continued-baseline");
            }
            var (graphSeconds, report) = Graph(warm ? "continued-graph-baseline" : "graph-seed");
            VerifyReport(contract, report);
            Require(!report.ContainsKey("operations"), "Unexpected graph profiling data");
            var outputs = Compare();
            if (warm)
            {
                generated.Restore();
                File.Delete(nonce);
                Record(new { @case = "continued-baseline", rawRestoreSeconds = restoreSeconds, rawSeconds, graphSeconds, comparedDllPdbResourceFiles = outputs.Count,
                    interpretation = "baseline restoration; excluded from scored medians" });
            }
            else Record(new
            {
                @case = cold ? "cold-build" : "setup", rawRestoreSeconds = restoreSeconds, rawBuildSeconds = rawSeconds,
                rawWorkflowSeconds = restoreSeconds + rawSeconds, graphWorkflowSeconds = graphSeconds, bootstrapSeconds = bootstrap,
                comparedDllPdbResourceFiles = outputs.Count, interpretation = cold ? "fresh outputs, declared tools/packages available; one cold observation"
                    : "setup includes Bazel bootstrap/package actions; not a scored cold row",
            });
            return outputs;
        }
        void Change(string kind, int sample)
        {
            if (kind == "body") edits.Body(token + "-" + sample);
            if (kind == "api") edits.Api("BenchmarkProbe", apiValue + sample);
        }
        void Score(string kind)
        {
            var rawTimes = new double[samples];
            var graphTimes = new double[samples];
            for (int sample = 0; sample < samples; ++sample)
            {
                edits.Restore();
                Graph(kind + "-baseline-" + sample, null);
                Execute(host.Build(), kind + "-raw-baseline-" + sample);
                Change(kind, sample);
                var label = kind + "-" + sample;
                bool first = sample % 2 == 0;
                if (first) rawTimes[sample] = Execute(host.Build(), label + "-raw");
                var (graphSeconds, report) = Graph(label + "-graph", kind != "no-op");
                graphTimes[sample] = graphSeconds;
                if (!first) rawTimes[sample] = Execute(host.Build(), label + "-raw");
                var outputs = Compare();
                if (kind != "no-op") edits.Verify(baseline!, outputs, kind);
                Record(new { @case = kind, sample, order = first ? "raw-first" : "graph-first", rawSeconds = rawTimes[sample],
                    graphSeconds, wholeGraphActionHit = kind == "no-op", comparedDllPdbResourceFiles = outputs.Count, runner = kind == "no-op" ? null : report });
            }
            Array.Sort(rawTimes);
            Array.Sort(graphTimes);
            Record(new { @case = kind + "-summary", rawMedianSeconds = Median(rawTimes), graphMedianSeconds = Median(graphTimes),
                rawRangeSeconds = new[] { rawTimes[0], rawTimes[^1] }, graphRangeSeconds = new[] { graphTimes[0], graphTimes[^1] } });
        }
        void Restore(string prefix = "")
        {
            edits.Restore();
            Execute(host.Build(), "raw-" + prefix + "original-restoration");
            Graph("graph-" + prefix + "original-restoration", null);
            Require(JsonNode.DeepEquals(Compare(), baseline), "Restored outputs differ");
        }
        void FailureControl()
        {
            generated.Restore();
            edits.Fail("invalid qualification source");
            Execute(GraphCommand(), "expected-compiler-failure", true);
            var file = GetFileName(mutation.Text("implementation"));
            Require(File.ReadLines(Combine(results, "expected-compiler-failure.log")).Any(line => line.Contains(file + "(") && line.Contains("error CS")),
                "Expected a source compiler error");
            edits.Restore();
            Change("body", samples + 20);
            var rawSeconds = Execute(host.Build(), "failure-recovery-raw");
            var (graphSeconds, runner) = Graph("failure-recovery-graph");
            Record(new { @case = "failure-recovery", rawSeconds, graphSeconds, comparedDllPdbResourceFiles = Compare().Count, runner });
            Restore("failure-");
        }
        void Diagnostics()
        {
            generated.Restore();
            Require(generated.Text.Contains("debug_binlog = False"), "Regenerate with binlog-capable ProjectSync");
            var line = build.Text.Split('\n').First(l => l.StartsWith("app_graph(name=\"graph\",", StringComparison.Ordinal));
            build.Edit(ReplaceOne(build.Text, line, ReplaceOne(line, "retain_intermediates=True", "retain_intermediates=True,debug_binlog=True")));
            var reader = Directory.CreateDirectory(Combine(results, "binlog-reader")).FullName;
            File.Copy(Combine(Repo, "tests/runtime/Inventory.csproj.txt"), Combine(reader, "Reader.csproj"));
            File.Copy(Combine(Repo, "tests/runtime/RawTimingLog.cs.txt"), Combine(reader, "Program.cs"));
            Execute(Start(results, Dotnet, "build", Combine(reader, "Reader.csproj"), "-c", "Release", "-p:UseSharedCompilation=false"), "reader-build");
            JsonArray Calls(string file) => JsonNode.Parse(Output(EnvironmentFor(Start(results, Dotnet,
                Combine(reader, "bin/Release/net11.0/Reader.dll"), file), raw)))!["compiled"]!.AsArray();
            int sample = samples;
            foreach (var kind in bodyOnly ? new[] { "body" } : ["body", "api"])
            {
                var label = kind + "-diagnostic";
                edits.Restore();
                Execute(host.Build(), label + "-raw-baseline");
                Graph(label + "-graph-baseline", null);
                Change(kind, sample++);
                var dir = Directory.CreateDirectory(Combine(raw, ".qualification")).FullName;
                var log = Combine(dir, label + ".binlog");
                var rawSeconds = Execute(host.Build(entries.Length > 1 ? log : "-bl:" + log + ";ProjectImports=None"), label + "-raw");
                var rawLog = Combine(results, label + "-raw.binlog");
                var graphLog = Combine(results, label + "-graph.binlog");
                File.Copy(Combine(dir, label + ".binlog"), rawLog);
                var (graphSeconds, runner) = Graph(label + "-graph", trace: true);
                Require((int)runner["buildNodeEvaluations"]! == 0, "Unexpected build evaluations");
                File.Copy(Combine(artifact, "report.binlog"), graphLog);
                var outputs = Compare();
                edits.Verify(baseline!, outputs, kind);
                var rawCompilerCalls = Calls(rawLog);
                var graphCompilerCalls = Calls(graphLog);
                Require(rawCompilerCalls.Count == (int)mutation["expectedMisses"]![kind]! && graphCompilerCalls.Count == compiled,
                    "Unexpected compiler invocation count: " + label);
                VerifyCompilerCalls(rawCompilerCalls, graphCompilerCalls);
                Record(new
                {
                    @case = label, graphSeconds, rawSeconds, compilerWorkEquivalent = rawCompilerCalls.Count == graphCompilerCalls.Count,
                    comparedDllPdbResourceFiles = outputs.Count, implementationDigest = outputs[mutation.Text("implDll")]!["sha256"],
                    referenceDigest = outputs[mutation.Text("refDll")]!["sha256"], runner, rawCompilerCalls, graphCompilerCalls,
                    interpretation = "binary log correctness control; excluded from scored medians",
                });
            }
            build.Restore();
            Restore("diagnostic-");
        }
        try
        {
            File.WriteAllText(host.ConfigPath, Config);
            baseline = Seed();
            if (!diagnosticsOnly)
            {
                if (!continuation) { Score("no-op"); Score("body"); }
                if (!bodyOnly) Score("api");
            }
            Restore();
            InstrumentBuild();
            for (int sample = 0; !diagnosticsOnly && sample < samples; ++sample)
            {
                File.WriteAllText(nonce, token + "-" + sample);
                var (graphSeconds, runner) = Graph("forced-rebuild-" + sample);
                Require(JsonNode.DeepEquals(Compare(), baseline), "Forced rebuild differs");
                Record(new { @case = "forced-rebuild", sample, graphSeconds, runner });
            }
            if (options.Has("--failure-recovery")) FailureControl();
            if (diagnostics) Diagnostics();
        }
        finally
        {
            edits.Restore();
            generated.RestoreIfChanged();
            build.RestoreIfChanged();
            File.Delete(nonce);
            if (original == null) File.Delete(host.ConfigPath);
            else original.Restore();
            Run(EnvironmentFor(Bazel(root, ["--output_base=" + outputBase, "shutdown"], Version), raw), null, check: false);
        }
    }
}
