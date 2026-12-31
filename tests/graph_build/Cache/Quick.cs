using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

internal static class Quick
{
    internal static int Run(bool crossHost, string[] args) => Qualification.QuickRun(crossHost, args);
    internal static void Test(string tempDirectory) => Qualification.QuickTest(tempDirectory);
}

internal sealed partial class Qualification : BazelRunner
{
    const string QuickSdk = "11.0.101", QuickBazel = "9.4.0";
    const string Greeting = "Hello from MSBuild and Bazel";
    static readonly string[] QuickSources = ["Library/Message.cs", "App/Program.cs", "Tests/Program.cs"];

    static string QuickWorkspace(string rules, string workspace)
    {
        CopyWorkspace(Combine(rules, "examples/quickstart"), workspace, excludeBuildOutputs: true);
        var module = Combine(workspace, "MODULE.bazel");
        var original = File.ReadAllText(module);
        var pattern = new Regex("""(local_path_override\(\s*module_name\s*=\s*"rules_msbuild",\s*path\s*=\s*)"[^"]+"(?=\s*,)""");
        Require(pattern.IsMatch(original), "Quickstart rules override not found");
        File.WriteAllText(module, pattern.Replace(original, m => m.Groups[1].Value + Literal(rules), 1));
        return workspace;
    }

    static string Invoke(ProcessStartInfo command, string? log = null, int timeout = 900)
    {
        command.RedirectStandardInput = command.RedirectStandardOutput = command.RedirectStandardError = true;
        var result = Execute(command, timeout);
        if (log != null) File.WriteAllText(log, result.Log);
        Require(result.Status == 0 && !result.Log.Contains("WARNING: Remote Cache:"), $"{command.FileName} failed or cache warned: {log ?? result.Log}");
        return result.Log;
    }

    internal static int QuickRun(bool crossHost, string[] args)
    {
        string? phase = crossHost ? args.FirstOrDefault() : null;
        if (crossHost && phase is not ("seed" or "action")) throw new ArgumentException("Expected seed or action");
        var options = new Options(crossHost ? args[1..] : args);
        string Required(string name) => options.Value(name) ?? throw new ArgumentException("--" + name + " is required");
        var rules = Required("rules");
        var revision = Required(crossHost ? "revision" : "expected-revision");
        var nonce = crossHost ? Required("nonce") : null;
        var seed = crossHost ? options.Value("seed") : null;
        var launcher = crossHost ? null : GetFullPath(Required("bazel"));
        var cache = options.Value(crossHost ? "acquisition" : "repository-cache");
        var output = options.Paths(1).Single();
        if (phase == "action" && !File.Exists(seed)) throw new ArgumentException("--seed is required for action and must name an existing report");
        if (!Regex.IsMatch(revision, @"^[0-9a-f]{40}\z")) throw new ArgumentException("Expected a full commit ID");
        bool arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;
        if (!OperatingSystem.IsLinux() || !arm && (crossHost || RuntimeInformation.OSArchitecture != Architecture.X64))
            throw new ArgumentException(crossHost ? "Requires Ubuntu ARM64 guest" : "Requires Linux x86_64 or aarch64");
        rules = Resolved(rules);
        if (!crossHost)
        {
            if (!File.Exists(launcher)) throw new ArgumentException("Specify an existing launcher");
            string Git(params string[] arguments) => Invoke(new ProcessStartInfo("git", arguments) { WorkingDirectory = rules }).Trim();
            if (Git("rev-parse", "HEAD") != revision || Git("status", "--porcelain") != "")
                throw new ArgumentException("Rules checkout must be clean at the full expected revision");
        }

        Fresh(output);
        var workspace = QuickWorkspace(rules, Combine(output, crossHost ? "workspace" : "quickstart"));
        if (crossHost)
            foreach (var path in QuickSources)
                File.AppendAllText(Combine(workspace, path), $"\n// Qualification nonce: {nonce}\n");

        var pins = Read(Combine(rules, "scripts/toolchains.json"));
        var dotnet = pins["dotnet"]!;
        var archive = arm ? dotnet["platforms"]!["linux-arm64"]! : dotnet;
        var digest = (string)archive["sha256"]!;
        var extra = new List<string>();
        if (cache != null)
        {
            cache = GetFullPath(cache);
            if (crossHost)
            {
                var downloads = Combine(cache, "downloads");
                Require(Digest(Combine(downloads, digest)) == digest, "Acquisition archive does not match SDK pin");
                var named = Combine(downloads, GetFileName(new Uri((string)archive["url"]!).AbsolutePath));
                if (!File.Exists(named)) File.CreateSymbolicLink(named, digest);
                extra.Add("--distdir=" + downloads);
                cache = Combine(cache, "repositories");
            }
            extra.Add("--repository_cache=" + cache);
        }
        if (!crossHost)
        {
            Require((string?)Read(Combine(workspace, "global.json"))["sdk"]!["version"] == QuickSdk &&
                (string?)dotnet["version"] == QuickSdk, "Expected reviewed SDK " + QuickSdk);
        }
        var cacheRoot = Combine(output, "http-cache");
        using var server = crossHost
            ? CacheServer.Proxy(Environment.GetEnvironmentVariable("RULES_MSBUILD_SHARED_CACHE_URL") ??
                throw new ArgumentException("Set RULES_MSBUILD_SHARED_CACHE_URL"), phase == "action")
            : CacheServer.Local(cacheRoot, 1L << 30);
        var report = crossHost ? new JsonObject
        {
            ["phase"] = phase, ["revision"] = revision, ["nonce"] = nonce, ["platform"] = "Linux/aarch64",
            ["inputTree"] = Products.Tree(workspace), ["verifierVersion"] = 2, ["fixtureSha256"] = Digest(typeof(Quick).Assembly.Location),
            ["toolchainPins"] = pins,
        } : new JsonObject
        {
            ["architecture"] = arm ? "aarch64" : "x86_64", ["rulesRevision"] = revision, ["sdk"] = QuickSdk,
            ["sdkArchiveSha256"] = digest, ["bazel"] = QuickBazel, ["phases"] = new JsonObject(),
        };
        ProcessStartInfo BazelCommand(string[] command)
        {
            if (crossHost) return RecoveryTools.Bazel(rules, workspace, command);
            var start = new ProcessStartInfo(launcher!, command) { WorkingDirectory = workspace };
            start.Environment["USE_BAZEL_VERSION"] = QuickBazel;
            return start;
        }

        JsonObject? baseline = null;
        void RunPhase(string step)
        {
            bool upload = step == "seed";
            var message = Greeting;
            if (step == "edit")
            {
                message += " (edited)";
                foreach (var source in QuickSources)
                {
                    var path = Combine(workspace, source);
                    var text = File.ReadAllText(path);
                    Require(text.Contains(Greeting), "Missing greeting in " + path);
                    File.WriteAllText(path, text.Replace(Greeting, message));
                }
            }
            if (!crossHost) server.Phase = step;
            string[] startup = ["--ignore_all_rc_files", "--host_jvm_args=-Xmx1024m",
                "--output_base=" + Combine(output, crossHost ? "bazel" : step + "-base")];
            List<string> flags = ["--jobs=2", "--local_test_jobs=1", "--disk_cache=", "--remote_cache=" + server.Url,
                "--remote_max_connections=" + (crossHost ? "4" : "8"), "--remote_cache_async=false", "--remote_download_outputs=all",
                "--remote_upload_local_results=" + (upload ? "true" : "false"), .. extra];
            if (!crossHost) flags.Add("--remote_timeout=60s");
            if (crossHost && upload) flags.Add("--remote_accept_cached=false");
            // Rebuild the runner independently without disabling cache lookups for the edited graph.
            if (step == "edit") flags.Add("--modify_execution_info=MSBuildGraphBootstrap=+no-remote-cache");
            try
            {
                var graphRoot = Combine(workspace, "bazel-bin/graph.graph");
                var entries = new List<JsonObject>();
                foreach (var name in new[] { "test", "app" })
                {
                    bool test = name == "test";
                    var log = Combine(output, crossHost ? (test ? "build" : "app") : step + "-" + name);
                    string? execution = !crossHost ? log + ".execution.json" : test ? Combine(output, "execution.json") : null;
                    List<string> cmd = [.. startup, test ? "test" : "run", test ? "//:tests" : "//:app"];
                    if (crossHost && test) cmd.Add("//:app");
                    cmd.AddRange(flags);
                    if (test && (crossHost || !upload)) cmd.Add("--nocache_test_results");
                    if (test) cmd.Add("--test_output=all");
                    if (execution != null) cmd.Add("--execution_log_json_file=" + execution);
                    var start = BazelCommand([.. cmd]);
                    if (crossHost && test) report["command"] = JsonSerializer.SerializeToNode(start.ArgumentList.Prepend(start.FileName));
                    var timer = Stopwatch.StartNew();
                    var text = Invoke(start, log + ".log");
                    if (crossHost) report[test ? "seconds" : "appSeconds"] = timer.Elapsed.TotalSeconds;
                    if (!test) Require(text.Split('\n').Contains(message), step + " app returned the wrong greeting");
                    if (test && !crossHost) Require(text.Contains("Executed 1 out of 1 test"), step + " test did not execute");
                    if (execution != null) entries.AddRange(Spawns(execution));
                    if (crossHost && test) CheckCross(report, entries, graphRoot, seed);
                }
                if (!crossHost)
                {
                    var tree = CheckLocal(report, entries, graphRoot, step);
                    Write(Combine(output, step + "-tree.json"), tree);
                    if (upload) baseline = tree;
                    else if (step == "consumer") Compare(baseline!, tree);
                    else
                    {
                        const string library = "workspace/Library/bin/Release/net11.0/Library.dll";
                        Require((string)baseline![library]!["sha256"]! != (string)tree[library]!["sha256"]!, "Library edit had no effect");
                    }
                }
            }
            finally
            {
                Invoke(BazelCommand([.. startup, "shutdown"]), crossHost ? null : Combine(output, step + "-shutdown.log"), 60);
            }
        }

        try
        {
            if (!crossHost) Require(Invoke(BazelCommand(["--version"]), timeout: 120).Contains(QuickBazel), "Expected Bazel " + QuickBazel);
            foreach (string step in phase == null ? new[] { "seed", "consumer", "edit" } : [phase])
                RunPhase(step);
        }
        finally
        {
            if (crossHost)
            {
                report["http"] = JsonSerializer.SerializeToNode(server.Counts);
                Write(Combine(output, "report.json"), report);
            }
            else Write(Combine(output, "http-counts.json"), server.Requests);
        }
        if (crossHost)
            Require(phase != "action" || server.Counts.GetValueOrDefault("PUT") == 0, "Consumer attempted PUT");
        else
        {
            var reads = new[] { "ac", "cas" }.ToDictionary(k => k, k => server.Reads.GetValueOrDefault("consumer|" + k));
            Require(reads.Values.All(n => n > 0), "Missing successful HTTP AC or CAS reads");
            Require(!server.Requests.Keys.Any(k => !k.StartsWith("seed|", StringComparison.Ordinal) && k.Contains("|PUT|")),
                "Read-only consumer attempted PUT");
            Require(server.Requests.GetValueOrDefault("seed|PUT|200") > 0, "Seed did not publish to the HTTP cache");
            report["httpRequests"] = JsonSerializer.SerializeToNode(server.Requests);
            report["consumerReads"] = JsonSerializer.SerializeToNode(reads);
            report["cacheBytes"] = server.Used;
            report["outputTreesMatch"] = true;
            Write(Combine(output, "report.json"), report);
        }
        Console.WriteLine(crossHost ? $"PASS {phase} {report["seconds"]} {report["http"]}" :
            "PASS: Linux quickstart recovered the seed, rebuilt the edit and matched runner hashes");
        return 0;
    }
}
