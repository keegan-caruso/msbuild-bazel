using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using static System.IO.Path;

internal sealed class RuntimeHost
{
    static readonly string Root = Environment.GetEnvironmentVariable("RULES_MSBUILD_TEST_ROOT") ?? Environment.CurrentDirectory;
    static readonly string Here = Combine(Root, "tests/host_tooling/RuntimeHost");
    static readonly string Version = File.ReadAllText(Combine(Root, ".bazelversion")).Trim();
    static readonly string Digest = "sha256:" + new string('a', 64);
    static readonly string Image = "runtime@" + Digest;
    const string Relay = "/var/host-services/shared-cache.sock";
    const string Cache = "https://cache.example:8443";
    readonly string work;
    readonly Dictionary<string, string> env;
    string Calls => Combine(work, "calls");
    string FileAt(string name) => Combine(work, name);

    static int Main(string[] args)
    {
        if (args is ["source" or "demo", ..]) return RuntimeSetup.Fixture(args);
        if (args is not ["self-test"]) throw new ArgumentException("Expected self-test");
        if (OperatingSystem.IsWindows()) { Console.WriteLine("Container controls require POSIX."); return 0; }
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var test = new RuntimeHost(temp.FullName);
            RuntimeSetup.StateChecks(temp.FullName);
            test.Apple();
            test.Demo();
            test.Linux();
            test.GuestScripts();
            Console.WriteLine("Runtime host command checks passed.");
            return 0;
        }
        finally { temp.Delete(true); }
    }
    RuntimeHost(string folder)
    {
        work = folder;
        env = new()
        {
            ["FIXTURE"] = folder, ["FIXTURE_SYSTEM"] = "Darwin", ["USE_BAZEL_VERSION"] = Version,
            ["PATH"] = folder + ":" + Environment.GetEnvironmentVariable("PATH"),
            ["RULES_MSBUILD_TEST_ROOT"] = FileAt("repo")
        };
        Directory.CreateDirectory(FileAt("repo/.git"));
        foreach (var name in new[] { ".bazelversion", "global.json", "msbuild/debian-trixie.sha256", "containers/debian-trixie.lock.json",
            "examples/source-runtime-app/source.json", "scripts/setup-source-runtime.sh", "scripts/source_runtime/bazel-options.sh",
            "scripts/source_runtime/relay.sh", "scripts/source_runtime/extract-rules.sh" })
        {
            var file = FileAt("repo/" + name);
            Directory.CreateDirectory(GetDirectoryName(file)!);
            File.Copy(Combine(Root, name), file);
        }
        File.WriteAllText(FileAt("meminfo"), "MemTotal: 8388608 kB\nSwapTotal: 0 kB\n");
        Script("container", File.ReadAllText(Combine(Here, "container.sh")));
        Script("git", "#!/bin/sh\nprintf '.bazelversion\\0scripts/setup-source-runtime.sh\\0scripts/source_runtime/relay.sh\\0scripts/build-apple-container-image.sh\\0'\n");
        Script("repo/scripts/build-apple-container-image.sh", "#!/bin/sh\nprintf '%s\\n' \"$RULES_MSBUILD_BAZELISK\" \"$RULES_MSBUILD_CONTAINER_TAG\"\n");
    }
    void Script(string name, string body)
    {
        File.WriteAllText(FileAt(name), body);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(FileAt(name), (UnixFileMode)493);
    }
    static void Check(bool test, string message)
    {
        if (!test) throw new InvalidDataException(message);
    }
    static void Save(string path, object value) => File.WriteAllText(path, JsonSerializer.Serialize(value));
    static JsonObject Read(string path) => JsonNode.Parse(File.ReadAllText(path))!.AsObject();
    static string Hash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    string Execute(string? error, string executable, params string[] args)
    {
        var command = new ProcessStartInfo(executable) { WorkingDirectory = work, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) command.ArgumentList.Add(arg);
        foreach (var key in command.Environment.Keys.Where(k => k.StartsWith("RULES_MSBUILD_")).ToArray()) command.Environment.Remove(key);
        foreach (var (key, value) in env) command.Environment[key] = value;
        using var process = Process.Start(command)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(15000)) { process.Kill(true); throw new TimeoutException(executable); }
        var message = stderr.Result;
        Check(error == null ? process.ExitCode == 0 : process.ExitCode != 0 && message.Contains(error, StringComparison.OrdinalIgnoreCase),
            $"Expected {error ?? "success"} from {string.Join(" ", args)}, got {process.ExitCode} {message}");
        return output.Result;
    }
    string[] Cli(string output, string? error, params string[] args)
    {
        File.WriteAllText(Calls, "");
        Execute(error, Environment.ProcessPath!, [typeof(RuntimeHost).Assembly.Location, output == "demo" ? "demo" : "source", FileAt(output), .. args]);
        return File.ReadAllText(Calls).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }
    void Worker(JsonObject state, string key, string status = "running", string? owner = null, string? image = null,
        long gib = 8, string? socket = null)
    {
        var label = key == "worker" ? "rules-msbuild.source-runtime" : "rules-msbuild.demo";
        var row = new
        {
            configuration = new
            {
                labels = new Dictionary<string, string> { [label] = owner ?? (string)state["id"]! },
                image = new { descriptor = new { digest = image ?? Digest } },
                resources = new { memoryInBytes = gib << 30 },
                mounts = socket == null ? [] : new[] { new { destination = Relay, source = socket } }
            },
            status = new { state = status }
        };
        Save(FileAt(state[key] + ".json"), new[] { row });
    }
    void Apple()
    {
        foreach (var (option, error) in new[] { ("--image=ubuntu:latest", "immutable"), ("--worker-memory-gib=0", "positive"),
            ("--worker-memory-gib=-1", "positive"), ("--worker-memory-gib=bad", "positive"), ("--cache-url=ftp://cache", "endpoint") })
            Cli("invalid", error, option);
        Cli("invalid", "does not exist", "--resume");
        Check(!Directory.Exists(FileAt("invalid")), "Bad options created state");
        var socket = FileAt("relay.sock");
        env["RULES_MSBUILD_SHARED_CACHE_SOCKET"] = socket;
        Cli("apple", "existing host UNIX socket", "--cache-url=" + Cache);
        using var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var cwd = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = work;
            server.Bind(new UnixDomainSocketEndPoint("relay.sock"));
        }
        finally { Environment.CurrentDirectory = cwd; }
        foreach (var url in new[] { "http://cache.example", "https://127.0.0.1", "https://user:pass@cache.example", Cache + "/?x", Cache + "/#fragment" })
            Cli("apple", "", "--cache-url=" + url);
        Check(!Directory.Exists(FileAt("apple")), "Invalid relay created state");
        var calls = Cli("apple", null, "--image=" + Image, "--cache-url=" + Cache, "--worker-memory-gib=12", "--bazel-cache-read-only");
        var file = FileAt("apple/setup.json");
        var state = Read(file);
        var recorded = (string)state["cacheSocket"]!;
        Check((bool)state["ready"]! && (int)state["workerMemoryGiB"]! == 12 && calls.Contains("12G") &&
            calls.Contains(recorded + ":" + Relay) && Array.IndexOf(calls, "extract-rules") < Array.IndexOf(calls, "relay") &&
            calls.Contains("--bazel-cache-read-only") && File.ReadAllText(FileAt("apple/runtime-linux-arm64.tar.gz")).Trim() == "package", "Worker creation");
        env["RULES_MSBUILD_SHARED_CACHE_SOCKET"] = FileAt("other");
        Cli("apple", "socket changed", "--run");
        env.Remove("RULES_MSBUILD_SHARED_CACHE_SOCKET");
        Check(Cli("apple", "memory changed", "--worker-memory-gib=8", "--run").Length == 0, "Memory override touched worker");
        env["USE_BAZEL_VERSION"] = "other";
        Check(Cli("apple", "Bazel version changed", "--resume").Length == 0, "Version override touched worker");
        env["USE_BAZEL_VERSION"] = Version;
        Worker(state, "worker", owner: "other");
        Cli("apple", "ownership", "--run");
        Worker(state, "worker", image: "different");
        Cli("apple", "image differs", "--run");
        Worker(state, "worker");
        Cli("apple", "memory differs", "--run");
        Worker(state, "worker", gib: 12, socket: "wrong");
        Cli("apple", "mount differs", "--run");
        Worker(state, "worker", "stopped", gib: 12, socket: recorded);
        calls = Cli("apple", null, "--run", "--", "--describe-runtime", "two words");
        Check(calls.Contains("start") && Array.IndexOf(calls, "start") < Array.IndexOf(calls, "relay") &&
            calls.TakeLast(4).SequenceEqual(["--bazel-cache-read-only", "--", "--describe-runtime", "two words"]), "Restore and forward");
        calls = Cli("apple", null, "--resume");
        Check(!calls.Contains("--resume") && calls.Contains("--bazel-cache-read-only"), "Restart in an empty or owned guest");
        File.Move(FileAt("apple/rules/scripts/setup-source-runtime.sh"), FileAt("apple/rules/scripts/setup-source-runtime.py"));
        Check(Cli("apple", null, "--resume").Contains("/source-runtime/rules/scripts/setup-source-runtime.py"), "Frozen guest launch command");
        Cli("apple", "options changed", "--cache-url=https://changed.example");
        state["sourceIdentity"] = "changed";
        Save(file, state);
        Check(Cli("apple", "matching owned setup inputs").Length == 0 && JsonNode.DeepEquals(state, Read(file)), "Changed identity overwrote state");
        state.Remove("workerMemoryGiB");
        state.Remove("cacheSocket");
        Save(file, state);
        Worker(state, "worker");
        Check(Cli("apple", null, "--test").Contains("--test"), "Legacy default worker");
        foreach (var value in new[] { "0", "-1", "true", "\"invalid\"" })
        {
            state["workerMemoryGiB"] = JsonNode.Parse(value);
            Save(file, state);
            Cli("apple", "invalid saved worker memory", "--run");
        }
    }
    void Demo()
    {
        var seed = Directory.CreateDirectory(FileAt("seed")).FullName;
        File.WriteAllText(Combine(seed, "inputs.tar.gz"), "inputs");
        Save(Combine(seed, "transfer.json"), new { inputsSha256 = Hash(Combine(seed, "inputs.tar.gz")) });
        Save(Combine(seed, "seed.json"), new { testCachePolicy = "yes" });
        Cli("demo", "does not exist", "--resume");
        env["RULES_MSBUILD_BAZELISK"] = FileAt("container");
        var first = Cli("demo", null, "--cache-url=" + Cache);
        env.Remove("RULES_MSBUILD_BAZELISK");
        string file = FileAt("demo/setup.json");
        var state = Read(file);
        string tag = "rules-msbuild-runtime-demo:" + state["id"];
        Check((string?)state["image"] == Image && first.Contains(tag) &&
            File.ReadAllLines(FileAt("demo/image-build.log")).SequenceEqual([FileAt("container"), tag]), "Frozen image build and pin");
        Check(first.Contains("/demo/rules/scripts/managed.sh") && (bool)state["ready"]! &&
            (string?)Read(FileAt("demo/consumer-config.json"))["inputsSha256"] == Hash(FileAt("demo/inputs.tar.gz")), "Guest provisioning");
        const string run = "--run=/tmp/fresh-demo";
        Cli("demo", "without a verified archive", run);
        Worker(state, "producer");
        Cli("demo", "Stop this setup", "--archive-producer");
        Worker(state, "producer", "stopped", "foreign");
        Cli("demo", "ownership", "--archive-producer");
        Worker(state, "producer", "stopped");
        Worker(state, "consumer");
        Execute(null, "bash", FileAt("demo/run.sh"), "/tmp/body", "--test-cache=no", "--body-edit");
        Check(File.ReadAllText(Calls).Contains("/tmp/body\0--test-cache=no\0--body-edit\0"), "Standalone demo control");
        var calls = Cli("demo", null, run);
        Check(calls.Contains("--require-test-recovery") && calls.Contains("--test-cache=yes"), "Recovery policy");
        calls = Cli("demo", null, run, "--test-cache=no");
        Check(!calls.Contains("--require-test-recovery") && calls.Contains("--test-cache=no") &&
            (string?)Read(file)["options"]!["testCache"] == "yes", "Actual execution override");
        state["options"]!.AsObject().Remove("testCache");
        Save(file, state);
        Save(FileAt("demo/seed.json"), new { });
        foreach (var args in new[] { new[] { run }, new[] { run, "--test-cache=no" } })
            Check(!Cli("demo", null, args).Any(a => a.StartsWith("--test-cache=") || a == "--require-test-recovery"), "Legacy guest policy");
        Cli("demo", "did not seed cached tests", run, "--test-cache=yes");
        File.WriteAllText(FileAt("demo/inputs.tar.gz"), "other");
        Check(!Cli("demo", "checkpoint changed", "--archive-producer").Contains("delete"), "Deleted unverified producer");
        state["completed"]!.AsArray().RemoveAt(3);
        Save(file, state);
        Cli("demo", "checkpoint changed", "--resume");
        File.WriteAllText(FileAt("demo/inputs.tar.gz"), "inputs");
        state["completed"]!.AsArray().Add("consumer");
        Save(file, state);
        File.WriteAllText(FileAt("interrupted"), "");
        Cli("demo", "non-zero exit", "--archive-producer");
        Check((string?)Read(file)["producerArchive"]!["seedSha256"] == Hash(FileAt("demo/seed.json")), "No durable deletion proof");
        File.Delete(FileAt("interrupted"));
        Check(Cli("demo", null, "--archive-producer").Contains("delete"), "Producer was not retired");
        Check(!Cli("demo", null, "--archive-producer").Contains("delete"), "Repeated deletion");
        Cli("demo", null, run);
        foreach (var name in new[] { "rules.tar", "inputs.tar.gz", "seed.json" })
        {
            var path = FileAt("demo/" + name);
            var bytes = File.ReadAllBytes(path);
            File.WriteAllText(path, "changed");
            Cli("demo", "changed", run);
            File.WriteAllBytes(path, bytes);
        }
    }
    void Linux()
    {
        env["FIXTURE_SYSTEM"] = "Linux";
        Cli("missing", "Apple Container", "--worker-memory-gib=12");
        Cli("missing", "does not exist", "--resume");
        Cli("missing", "endpoint", "--cache-url=ftp://cache");
        Check(!Path.Exists(FileAt("missing")), "Invalid Linux options created output");
        var sdk = Directory.CreateDirectory(FileAt("SDK with spaces")).FullName;
        var version = (string)Read(Combine(Root, "global.json"))["sdk"]!["version"]!;
        Script("SDK with spaces/dotnet", $"#!/bin/sh\necho {version}\n");
        const string bazel = """
            #!/bin/sh
            printf '%s\n' "$0" "$PWD" "$USE_BAZEL_VERSION" "$@" >> "$FIXTURE/bazel.calls"
            case "$*" in
                *--print-sdk-root*)
                    if [ -f "$FIXTURE/noisy" ]; then echo unexpected; fi
                    echo "$FIXTURE/SDK with spaces" ;;
                --version) echo "bazel $USE_BAZEL_VERSION" ;;
                *cquery*) exit 42 ;;
                *) printf '%s\n' "$@" ;;
            esac
            """;
        foreach (var name in new[] { "bazelisk", "preferred bazel", "custom bazelisk" }) Script(name, bazel);
        env["RULES_MSBUILD_BAZEL"] = FileAt("preferred bazel");
        env["RULES_MSBUILD_BAZELISK"] = FileAt("custom bazelisk");
        env["RULES_MSBUILD_BAZEL_MODE"] = "batch";
        env["USE_BAZEL_VERSION"] = "";
        var calls = FileAt("bazel.calls");
        File.WriteAllText(FileAt("noisy"), "");
        Cli("bad-sdk", "one SDK root");
        File.Delete(FileAt("noisy"));
        var query = File.ReadAllLines(calls);
        Check(query[0].EndsWith("preferred bazel") && File.Exists(Combine(query[1], "scripts/setup-source-runtime.sh")) &&
            query.Skip(2).SequenceEqual([Version, "--batch", "run", "//tests/suites:dotnet", "--", "--print-sdk-root"]), "SDK query");
        env["RULES_MSBUILD_BAZEL"] = "";
        env["RULES_MSBUILD_DOTNET_ROOT"] = FileAt("missing-sdk");
        Cli("missing-sdk-output", "missing bootstrap tool");
        env["RULES_MSBUILD_DOTNET_ROOT"] = sdk;
        File.WriteAllText(calls, "");
        var cache = "https://cache.invalid/$(touch " + FileAt("injected") + ")";
        // Stop at the first acquisition. Neither the SDK nor the source is downloaded.
        Cli("linux", "42", "--registry=file:///registry with spaces", "--repository-cache=" + FileAt("acquisition cache"),
            "--cache-url=" + cache, "--bazel-cache-read-only");
        var log = File.ReadAllLines(calls);
        Check(log[0].EndsWith("custom bazelisk") && log[3] == "--version" && log.Count(a => a == "--batch") == 1 &&
            !log.Contains("--print-sdk-root") && log.Contains("--registry=file:///registry with spaces") &&
            log.Contains("--remote_cache=" + cache) && log.Contains("--remote_max_connections=8") &&
            log.Contains("--remote_timeout=60s") && log[^1] == "--remote_upload_local_results=false" &&
            !log.Any(a => a.StartsWith("--action_env=")) && !Path.Exists(FileAt("injected")), "Nested Bazel arguments");
        var wrapper = FileAt("linux/bazelisk.sh");
        var run = Execute(null, wrapper, "run", "//:app", "--", "--remote_upload_local_results=true").TrimEnd().Split('\n');
        Check(run.TakeLast(3).SequenceEqual(["--remote_upload_local_results=false", "--", "--remote_upload_local_results=true"]), "App options");
        foreach (var option in new[] { "--remote_upload_local_results", "--remote_upload_local_results=true" })
            Execute("Cannot override", wrapper, "build", "//:app", option);
        foreach (var option in new[] { "--noremote_upload_local_results", "--remote_upload_local_results=false" })
            Check(Execute(null, wrapper, "test", "//:app", option).TrimEnd().EndsWith("--remote_upload_local_results=false"), "Cache override");
        env["RULES_MSBUILD_BAZELISK"] = "";
        File.WriteAllText(calls, "");
        Cli("default", "42");
        Check(File.ReadAllLines(calls)[0].EndsWith("/bazelisk") &&
            !Execute(null, FileAt("default/bazelisk.sh"), "build", "//:app").Contains("--remote_"), "Default executable and cache policy");
        env["RULES_MSBUILD_BAZEL"] = FileAt("does-not-exist");
        Cli("missing-bazel", "Provide RULES_MSBUILD_BAZEL");
    }
    void GuestScripts()
    {
        var folder = Combine(Root, "scripts/source_runtime");
        var extract = File.ReadAllText(Combine(folder, "extract-rules.sh")).Replace("/source-runtime/rules", FileAt("rules")).Replace("/host/rules.tar", FileAt("rules.tar"));
        Script("tar", "#!/bin/sh\necho tar >> \"$FIXTURE/tar.log\"\n");
        foreach (var stamp in new[] { "a", "a", "b" }) Execute(null, "sh", "-c", extract, "extract-rules", stamp);
        Check(File.ReadAllLines(FileAt("tar.log")).Length == 2 && File.ReadAllText(FileAt("rules/.rules.sha256")).Trim() == "b", "Extraction stamp");
        using var mounted = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var mountedPath = Combine("/tmp", "msb-relay-" + Guid.NewGuid().ToString("N")[..12] + ".sock");
        mounted.Bind(new UnixDomainSocketEndPoint(mountedPath));
        var relay = File.ReadAllText(Combine(folder, "relay.sh")).Replace("/tmp/rules-msbuild-source-runtime-relay", FileAt("relay"))
            .Replace("/source-runtime/rules", Root).Replace("/var/host-services/shared-cache.sock", mountedPath)
            .Replace("bash \"$rules/scripts/managed.sh\"", "bash \"$FIXTURE/child\"");
        env["RULES_MSBUILD_RELAY_STARTUP_SECONDS"] = "1";
        try
        {
            foreach (var timeout in new[] { false, true })
            {
                Script("child", timeout ? "#!/bin/sh\necho \"$@\" > \"$FIXTURE/bootstrap\"\necho $$ > \"$FIXTURE/pid\"\nexec sleep 30\n" : "#!/bin/sh\necho \"$@\" > \"$FIXTURE/bootstrap\"\nexit 7\n");
                Execute(timeout ? "timed out" : "", "sh", "-c", relay, "relay", Cache);
                Check(!File.Exists(FileAt("relay.pid")) && !File.Exists(FileAt("relay.ready")), "Stale relay state");
                Check(File.ReadAllText(FileAt("bootstrap")).Contains("tests/graph_build/Cache/Cache.csproj guest --url " + Cache), "Incorrect guest invocation");
                if (timeout)
                {
                    int pid = int.Parse(File.ReadAllText(FileAt("pid")));
                    Check(SpinWait.SpinUntil(() => !Process.GetProcesses().Any(p => p.Id == pid), 1500), "Relay child still running");
                }
            }
            using var unrelated = Process.Start("sleep", "30")!;
            try
            {
                File.WriteAllText(FileAt("relay.pid"), unrelated.Id.ToString());
                File.WriteAllText(FileAt("relay.ready"), "");
                Script("child", "#!/bin/sh\nexit 7\n");
                Execute("", "sh", "-c", relay, "relay", Cache);
                Check(!unrelated.HasExited, "Relay startup stopped an unrelated PID");
            }
            finally { if (!unrelated.HasExited) unrelated.Kill(); unrelated.WaitForExit(); }

        }
        finally { mounted.Dispose(); File.Delete(mountedPath); }
    }
}
