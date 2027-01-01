using System.Globalization;
using System.Text.RegularExpressions;

internal sealed partial class Qualification
{
    private static readonly string[] RuntimeAffected = ["core", "native_test", "web"];
    internal static readonly string[] RuntimeTests = ["control", "core", "native_test", "stable", "web"];

    private static void RuntimeCheckInputs(string name, IEnumerable<string> inputs, string package = "native_probe")
    {
        var paths = inputs.ToArray();
        Require(!paths.Any(path => path.EndsWith(".dbg", StringComparison.Ordinal)), $"{name}: debugger files leaked into execution");
        if (name is "core" or "web")
        {
            bool web = paths.Any(path => path.Contains("/shared/Microsoft.AspNetCore.App/", StringComparison.Ordinal));
            Require(web == (name == "web") && paths.Any(path => path.Contains("/shared/Microsoft.NETCore.App/", StringComparison.Ordinal)),
                $"{name}: wrong shared frameworks");
            Require(!paths.Any(path => new[] { "/sdk/", "/packs/", "/templates/" }.Any(part => path.Contains(part, StringComparison.Ordinal))),
                $"{name}: leaked compiler inputs");
            return;
        }
        string[]? expected = name switch { "native_test" => ["libSystem.Native.so"], "control" => ["libclrjit.so"], "stable" => [], _ => null };
        var libraries = paths.Where(path => path.Contains($"/{package}/view_", StringComparison.Ordinal)).Select(path => path.Split('/')[^1]).ToArray();
        Require(expected != null && libraries.SequenceEqual(expected), $"{name}: unexpected candidate libraries {Literal(libraries)}");
    }

    private sealed record ComponentEdit(string Component, string Digest);

    private static void RuntimeCheckSpawns(IEnumerable<JsonObject> rows, string phase, bool remote, bool verbose = true, bool stripped = false, ComponentEdit? edit = null)
    {
        string? component = edit?.Component;
        bool recover = phase == "recover";
        string runner = recover ? "remote cache hit" : remote ? "remote" : "linux-sandbox";
        Dictionary<string, int> counts = [], tested = [];
        List<(string Kind, string Label, int Code)> failures = [];
        foreach (var row in rows)
        {
            string kind = row["mnemonic"]!.ToString();
            NativeIncrement(counts, kind);
            Require((string?)row["runner"] == runner && ((bool?)row["cacheHit"] ?? false) == recover,
                $"{phase}: unexpected {kind} runner or status: {row["runner"]}");
            int code = (int?)row["exitCode"] ?? 0;
            if (code != 0) failures.Add((kind, row["targetLabel"]!.ToString(), code));
            if (kind == "MSBuildGraph")
                Require(row["inputs"]!.AsArray().Any(input => input!["path"]!.ToString().Contains("/packs/Microsoft.NETCore.App.Ref/", StringComparison.Ordinal) &&
                    input["path"]!.ToString().EndsWith("/System.Runtime.dll", StringComparison.Ordinal)), "Missing compiler reference pack");
            if (kind != "TestRunner") continue;
            string name = row["targetLabel"]!.ToString().Split(':')[^1];
            string[] paths = row["inputs"]!.AsArray().Select(input => input!["path"]!.ToString())
                .Where(path => path.Contains(".runfiles/", StringComparison.Ordinal)).ToArray();
            string first = row["commandArgs"]?.AsArray().FirstOrDefault()?.ToString() ?? "";
            if (paths.Length == 0 && first.EndsWith("/generate-xml.sh", StringComparison.Ordinal)) continue;
            if (phase != "missing") RuntimeCheckInputs(name, paths, (component ?? "native") + "_probe");
            if (edit != null && name is "core" or "web")
            {
                string library = component == "jit" ? "libclrjit.so" : "libcoreclr.so";
                Require(row["inputs"]!.AsArray().Any(input => input!["path"]!.ToString().Contains(".runfiles/", StringComparison.Ordinal) &&
                    input["path"]!.ToString().EndsWith("/shared/Microsoft.NETCore.App/11.0.1/" + library, StringComparison.Ordinal) &&
                    (string?)input["digest"]?["hash"] == edit.Digest), $"{phase}: missing {library} digest in runfiles");
            }
            NativeIncrement(tested, name);
        }
        if (verbose) Console.WriteLine($"{phase} {runner} {Literal(counts)} {Literal(tested.Keys.Order(StringComparer.Ordinal))}");
        if (phase == "missing")
        {
            Require(failures.SequenceEqual([("TestRunner", "//native_probe:missing", 1)]) &&
                NativeEqual(tested, new() { ["missing"] = 1 }), "Expected only the missing-library test to fail");
            return;
        }
        Require(failures.Count == 0, $"{phase}: failed actions {Literal(failures)}");
        if (phase == "noop") { Require(counts.Count == 0, "No-op ran actions"); return; }
        if (phase == "sources") { Require(NativeCount(counts, "SourceSdkNativeSources") == 1, "Expected a fresh source projection"); return; }
        bool edited = phase == "edit";
        Require(NativeEqual(tested, ExpectedTests(phase, component).ToDictionary(name => name, _ => 1)),
            $"{phase}: unexpected test counts {Literal(tested)}");
        Require(NativeCount(counts, "MSBuildGraph") == (edited ? 0 : 1), $"{phase}: unexpected managed compilation");
        if (component != null)
        {
            // The paired object build just completed. Tests must reuse both links.
            Require(NativeCount(counts, "RuntimeNativeCompile") == 0 && NativeCount(counts, "RuntimeNativeLink") == 0 &&
                NativeCount(counts, "SourceSdkNativeEdit") == 1 && NativeCount(counts, "SourceRuntimeLayout") == 1 &&
                NativeCount(counts, "SourceRuntimeFramework") == 2, $"{phase}: unexpected {component} runtime actions");
            return;
        }
        Require(NativeCount(counts, "SourceRuntimeLibrary") == 0 && NativeCount(counts, "SourceRuntimeParts") == (edited ? 0 : 1),
            $"{phase}: expected direct libraries and a stable JIT");
        Require(NativeCount(counts, "SourceSdkNativeEdit") == 0 && NativeCount(counts, "SourceRuntimeLayout") == 0 &&
            NativeCount(counts, "SourceRuntimeFramework") == 2, $"{phase}: expected only the two framework views");
        int expectedStrips = edited ? 1 : 6;
        Require(NativeCount(counts, "SourceSdkRuntimeSymbols") == 0 && NativeCount(counts, "SourceSdkStripRuntime") == (stripped ? expectedStrips : 0),
            $"{phase}: unexpected symbol or strip actions");
        if (edited)
        {
            counts.Remove("TestRunner");
            Dictionary<string, int> expected = new() { ["RuntimeNativeCompile"] = 2, ["RuntimeNativeArchive"] = 1,
                ["RuntimeNativeLink"] = 1, ["SourceRuntimeFramework"] = 2 };
            if (stripped) expected["SourceSdkStripRuntime"] = 1;
            Require(NativeEqual(counts, expected), "Unexpected edit actions: " + Literal(counts));
        }
    }

    private static string[] ExpectedTests(string phase, string? component) => phase switch
    {
        "noop" => [],
        "edit" when component == "jit" => ["control", "core", "web"],
        "edit" when component == "coreclr" => ["core", "web"],
        "edit" => RuntimeAffected,
        _ => RuntimeTests,
    };

    internal static void CheckRuntimeTests(string component, string phase, string digest, bool remote)
    {
        string directory = Combine(component + "_probe", "evidence");
        string name = "tests-" + phase;
        string prefix = Combine(directory, name);
        RuntimeCheckSpawns(ExecutionLogs.Records(prefix + ".json"), phase, remote, edit: new(component, digest));
        var summary = NativeSummarize(directory, name);
        string Label(string test) => $"//{component}_probe:{test}";
        var affected = ExpectedTests(phase, component);
        Require(summary.tests_rerun.SequenceEqual(affected.Select(Label)) &&
            summary.tests_cached.SequenceEqual(RuntimeTests.Except(affected).Select(Label)), $"{name}: unexpected test cache results");
        string text = File.ReadAllText(prefix + ".log");
        foreach (string test in affected)
        {
            string? mode = test switch { "core" or "web" => test, "control" when component == "jit" => "jit", _ => null };
            if (mode != null) Require(text.Contains($"runtime-probe {mode} {digest}", StringComparison.Ordinal),
                $"{name}: {mode} did not load {component} digest {digest}");
        }
    }

    private sealed record RuntimeOptions(string Phase, string Producer, string Cache, string? Layout = null,
        bool StripRuntime = false, string? RepositoryCache = null, string? Executor = null, string? RemoteDownloadRegex = null,
        int Jobs = 2, string LockfileMode = "off");

    private static string[] RuntimeFlags(RuntimeOptions options, string phase)
    {
        List<string> flags = ["--jobs=" + options.Jobs, "--lockfile_mode=" + options.LockfileMode,
            "--disk_cache=", "--remote_max_connections=4", "--remote_cache_async=false", "--remote_download_outputs=toplevel",
            "--remote_timeout=7200", "--remote_cache=" + options.Cache, "--noremote_local_fallback"];
        if (!string.IsNullOrEmpty(options.RepositoryCache)) flags.AddRange(["--repository_cache=" + options.RepositoryCache, "--repo_contents_cache="]);
        if (phase == "recover")
        {
            // Bazel can still upload command.profile.gz through the build event protocol when action uploads are disabled.
            // Nested workers can lack the linux-sandbox strategy. Recovery rejects
            // every cache miss and verifies that no execution strategy ran.
            flags.AddRange(["--experimental_remote_require_cached", "--noremote_upload_local_results",
                "--experimental_build_event_upload_strategy=local", "--remote_executor=", "--spawn_strategy=sandboxed"]);
        }
        else
        {
            flags.Add("--noremote_accept_cached");
            if (!string.IsNullOrEmpty(options.Executor))
            {
                if (!string.IsNullOrEmpty(options.RemoteDownloadRegex)) flags.Add("--remote_download_regex=" + options.RemoteDownloadRegex);
                flags.AddRange(["--remote_executor=" + options.Executor, "--spawn_strategy=remote", "--noremote_upload_local_results"]);
            }
            else flags.Add("--spawn_strategy=linux-sandbox");
        }
        return [.. flags];
    }

    private string[]? RuntimeRun(RuntimeOptions options, string outputBase, string phase)
    {
        bool source = phase == "sources";
        string[] targets = phase == "missing" ? ["missing"] : source ? ["reference_sources_clean"] : ["native_edit", .. RuntimeTests];
        string prefix = GetFullPath(Combine("native_probe/evidence", phase));
        string trace = prefix + ".json", log = prefix + ".log";
        List<string> command = ["--batch", "--ignore_all_rc_files", "--host_jvm_args=-Xmx1400m", "--output_base=" + outputBase,
            source ? "build" : "test", "--extra_toolchains=@stable//:all", "--execution_log_json_file=" + trace,
            "--profile=" + prefix + ".profile.gz", "--build_event_json_file=" + prefix + ".bep", .. RuntimeFlags(options, phase)];
        if (!source)
        {
            command.Add("--test_output=all");
            if (string.IsNullOrEmpty(options.Executor)) command.Add("--local_test_jobs=1");
        }
        command.AddRange(targets.Select(name => "//native_probe:" + name));
        // Let Bazelisk honor the consumer's .bazelversion when the caller hasn't selected a version.
        var start = new ProcessStartInfo(Env("RULES_MSBUILD_BAZELISK", "bazelisk"), command) { WorkingDirectory = Environment.CurrentDirectory };
        int status = RunLogged(start, log);
        string text = File.ReadAllText(log);
        if (phase == "missing")
        {
            Require(status == 3 && text.Contains("Missing declared probe.so", StringComparison.Ordinal), "Missing library did not fail as expected");
            RuntimeCheckSpawns(ExecutionLogs.Records(trace), phase, !string.IsNullOrEmpty(options.Executor));
            return null;
        }
        if (status != 0 || text.Contains("WARNING: Remote Cache:", StringComparison.Ordinal))
        {
            Console.WriteLine(text[Math.Max(0, text.Length - 4000)..]);
            throw new InvalidDataException($"Failed {phase}, see {log}");
        }
        RuntimeCheckSpawns(ExecutionLogs.Records(trace), phase, !string.IsNullOrEmpty(options.Executor), stripped: options.StripRuntime);
        if (phase is "sources" or "noop") return null;
        string[] hashes = NativeProbe.Hashes("native_objects/edit");
        string kind = options.StripRuntime ? "SourceSdkStripRuntime" : "SourceRuntimeParts";
        Dictionary<string, string> outputs = [];
        foreach (var row in ExecutionLogs.Records(trace).Where(row => (string?)row["mnemonic"] == kind))
            foreach (var item in row["actualOutputs"]!.AsArray())
            {
                string path = item!["path"]!.ToString();
                if (path.EndsWith("/libclrjit.so", StringComparison.Ordinal) || path.EndsWith("/libSystem.Native.so", StringComparison.Ordinal))
                    outputs[path.Split('/')[^1]] = item["digest"]!["hash"]!.ToString();
            }
        string loaded = options.StripRuntime ? outputs["libSystem.Native.so"] : hashes[0];
        foreach (string mode in new[] { "core", "web", "native" })
            Require(text.Contains($"runtime-probe {mode} {loaded}", StringComparison.Ordinal), $"{phase}: {mode} did not use {loaded}");
        if (phase is "clean" or "recover")
        {
            string jit = outputs["libclrjit.so"];
            Require(text.Contains($"runtime-probe jit {jit}", StringComparison.Ordinal), $"{phase}: control did not load the baseline JIT {jit}");
        }
        Console.WriteLine($"{phase} {hashes[0]} {hashes[1]}");
        return hashes;
    }

    private static RuntimeOptions RuntimeArguments(string[] args)
    {
        List<string> remaining = [.. args];
        string? layout = Option(remaining, "--layout"), cache = Option(remaining, "--cache"), repository = Option(remaining, "--repository-cache"),
            executor = Option(remaining, "--executor"), regex = Option(remaining, "--remote-download-regex"), jobs = Option(remaining, "--jobs");
        string mode = Option(remaining, "--lockfile-mode") ?? Option(remaining, "--lockfile_mode") ?? "off";
        bool strip = remaining.Remove("--strip-runtime");
        if (remaining.Count != 2 || remaining.Any(value => value.StartsWith("--", StringComparison.Ordinal)) || remaining[0] is not ("seed" or "recover"))
            throw new ArgumentException("Expected seed|recover PRODUCER --cache CACHE [--layout LABEL] [--strip-runtime]");
        if (cache == null) throw new ArgumentException("Missing --cache");
        int count = jobs == null ? 2 : int.Parse(jobs, CultureInfo.InvariantCulture);
        if (count < 1) throw new ArgumentException("Expected a positive job limit");
        if (mode is not ("off" or "update" or "error")) throw new ArgumentException("Expected lockfile mode off, update or error");
        if (remaining[0] == "recover" && !string.IsNullOrEmpty(executor)) throw new ArgumentException("Recovery requires the cache alone");
        if (!string.IsNullOrEmpty(regex) && string.IsNullOrEmpty(executor)) throw new ArgumentException("--remote-download-regex requires a remote seed with --executor");
        return new(remaining[0], remaining[1], cache, layout, strip, repository, executor, regex, count, mode);
    }

    internal static void DeclareRuntimeTests(string producer, string layout, string component, string library, bool strip = false)
    {
        if (!Regex.IsMatch(layout, @"\A(@[\w-]+)?//[\w/.-]*:[\w.-]+\z", RegexOptions.CultureInvariant))
            throw new ArgumentException("Expected a fully qualified SDK layout label");
        string objects = component == "system_native" ? "native" : component;
        string package = objects + "_probe";
        string template = File.ReadAllText(Combine(Here, "runtime_views/BUILD.bazel.in"));
        foreach (var (key, value) in new Dictionary<string, string>
        {
            ["producer"] = producer, ["rid"] = NativeProbe.Rid, ["layout"] = layout,
            ["runtime"] = strip ? "stripped" : "candidate", ["component"] = component, ["objects"] = objects, ["library"] = library,
            ["views"] = component == "system_native" ? "native_runtime_views" : "source_runtime_views",
            ["strip"] = component == "system_native" ? """stripped_candidate(name = "stripped", layout = ":candidate", testonly = True)""" : "",
        })
            template = template.Replace("${" + key + "}", value, StringComparison.Ordinal).Replace("$" + key, value, StringComparison.Ordinal);
        File.AppendAllText(Combine(package, "BUILD.bazel"), template);
        foreach (string name in new[] { "RuntimeProbe.csproj", "Program.cs" })
            File.Copy(Combine(Here, "runtime_views", name), Combine(package, name), overwrite: true);
    }

    internal static void RuntimeViews(string[] args)
    {
        var options = RuntimeArguments(args);
        var suite = new Qualification();
        const string selected = "native_probe/pal_time.c", receipt = "native_probe/evidence/edited.sha256.json";
        using var outputBase = new TemporaryDirectory("runtime-views-");
        if (options.Phase == "recover")
        {
            string[] actual = suite.RuntimeRun(options, outputBase.FullName, "recover")!;
            Require(actual.SequenceEqual(Read(receipt).Deserialize<string[]>()!), "Recovered products differ");
            return;
        }
        NativeProbe.Declare(options.Producer);
        DeclareRuntimeTests(options.Producer, options.Layout ?? $"@{options.Producer}//:layout", "system_native", NativeProbe.Libraries[0], options.StripRuntime);
        using (File.Open(selected, FileMode.OpenOrCreate)) { }
        suite.RuntimeRun(options, outputBase.FullName, "sources");
        var (original, changed) = NativeProbe.PalTimeInputs();
        File.WriteAllBytes(selected, original);
        string[] clean = suite.RuntimeRun(options, outputBase.FullName, "clean")!;
        suite.RuntimeRun(options, outputBase.FullName, "noop");
        File.WriteAllBytes(selected, changed);
        string[] edited = suite.RuntimeRun(options, outputBase.FullName, "edit")!;
        Require(!clean.Zip(edited).Any(pair => pair.First == pair.Second), "Expected both native products to change");
        suite.RuntimeRun(options, outputBase.FullName, "missing");
        Write(receipt, edited);
    }
}
