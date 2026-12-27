using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using static System.IO.Path;

internal static partial class Preparation
{
    const string Base = "/demo";
    const string Host = "/host";
    static string Evidence(string name) => Combine(Base, "evidence", name + "-" + Guid.NewGuid().ToString("N")[..8]);

    static void ProbeCache(string cache, bool readOnly, HttpClient client)
    {
        byte[] probe = "rules-msbuild-runtime-demo-cache-probe"u8.ToArray();
        var url = cache.TrimEnd('/') + "/cas/" + Convert.ToHexStringLower(SHA256.HashData(probe));
        if (!readOnly)
        {
            using var result = client.PutAsync(url, new ByteArrayContent(probe)).GetAwaiter().GetResult();
            Require(result.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.NoContent, "Cache PUT failed");
        }
        using var response = client.GetAsync(url).GetAwaiter().GetResult();
        if (readOnly && response.StatusCode == HttpStatusCode.NotFound)
            return;
        response.EnsureSuccessStatusCode();
        Require(response.StatusCode == HttpStatusCode.OK && response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult().SequenceEqual(probe),
            "Cache preflight bytes differ");
    }

    static void Demo(List<string> args)
    {
        string? input = Option(args, "--workspace"), archive = Option(args, "--archive");
        Require(args.Count == 1 && args[0] is "producer" or "consumer" or "pack", "Expected demo producer, consumer, or pack");
        if (args[0] == "pack")
        {
            Require(input != null && archive != null, "Demo pack requires --workspace and --archive");
            Console.WriteLine(Pack(GetFullPath(input!), archive!));
            return;
        }
        Require(OperatingSystem.IsLinux() && RuntimeInformation.OSArchitecture == Architecture.Arm64, "Expected Linux arm64");
        string mode = args[0];
        using var setupLock = File.Open(Combine(Base, mode + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var config = Read(Combine(Base, "config.json"));
        var release = File.ReadLines("/etc/os-release").Where(line => line.Contains('=')).Select(line => line.Split('=', 2))
            .ToDictionary(pair => pair[0], pair => pair[1].Trim('"'));
        Require(release["ID"] == "ubuntu" && release["VERSION_ID"] == "26.04", "Use the qualified Ubuntu 26.04 boundary");
        if (mode == "producer" && config["preparedSha256"] == null)
            Run("bash", ["-ec", "for tool in clang-18 cmake ninja pkg-config bwrap; do command -v \"$tool\"; done"]);

        string version = config["bazelVersion"]!.ToString(), cache = config["cacheUrl"]!.ToString();
        Environment.SetEnvironmentVariable("USE_BAZEL_VERSION", version);
        Environment.SetEnvironmentVariable("RULES_MSBUILD_TEST_REPOSITORY_CACHE", Base + "/repository-cache");
        string progress = Combine(Base, mode + "-progress.json");
        var state = File.Exists(progress) ? Read(progress) : new JsonObject { ["identity"] = config.DeepClone(), ["completed"] = new JsonArray() };
        Require(JsonNode.DeepEquals(state["identity"], config), "Setup inputs changed; use a fresh setup directory");
        Directory.CreateDirectory(Base + "/evidence");
        bool Completed(string name) => Strings(state["completed"]).Contains(name);
        void Complete(string name)
        {
            state["completed"]!.AsArray().Add(name);
            Write(progress, state);
        }
        const string bootstrap = Base + "/consumer-bootstrap", seedBase = Base + "/seed-bazel", preparation = Base + "/preparation";
        void Step(string name, Action<string> action, string? owned = null)
        {
            if (Completed(name))
                return;
            long available = long.Parse(Run("df", ["-Pk", Host]).Trim().Split('\n')[^1].Split(' ', StringSplitOptions.RemoveEmptyEntries)[3]);
            Require(available >= 12 * 1024 * 1024, "At least 12 GiB physical host headroom required");
            if (owned != null && Directory.Exists(owned))
            {
                Require(owned is bootstrap or seedBase || GetFullPath(owned).StartsWith(preparation + "/"), "Unexpected cleanup path");
                string oldBase = owned is bootstrap or seedBase ? owned : Combine(owned, "sync-bazel");
                if (Directory.Exists(oldBase))
                    RunProcess(RecoveryTools.Bazel(Root, Root, ["--output_base=" + oldBase, "shutdown"]));
                Directory.Delete(owned, true);
            }
            action(Evidence(name) + ".log");
            Complete(name);
            Run("fstrim", ["/"]);
            Console.WriteLine("PASS: " + name);
        }
        Step("tools", log =>
        {
            Require(Run(Combine(SdkRoot, "dotnet"), ["--version"], Root, log: log).Trim() == SdkVersion, "Unexpected SDK version");
            var bazel = RunProcess(RecoveryTools.Bazel(Root, Root, ["--version"]), log).Trim();
            Require(bazel == "bazel " + version || bazel == "bazel " + version + "- (@non-git)", "Unexpected Bazel version");
        });
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        ProbeCache(cache, mode == "consumer", client);
        Run("bwrap", ["--unshare-all", "--ro-bind", "/", "/", "--proc", "/proc", "--dev", "/dev", "/bin/true"]);

        if (mode == "consumer")
        {
            const string consumer = Base + "/consumer";
            if (!Completed("unpack"))
            {
                RemoveDirectory(consumer);
                Unpack(Host + "/inputs.tar.gz", config["inputsSha256"]!.ToString(), consumer);
                File.Copy(Host + "/seed.json", Base + "/seed.json", true);
                Complete("unpack");
            }
            Step("acquisition", log =>
            {
                string trace = Base + "/evidence/acquisition.execution.json";
                ProcessStartInfo Bazel(params string[] command) => RecoveryTools.Bazel(Root, consumer + "/workspace",
                    ["--nosystem_rc", "--nohome_rc", "--noworkspace_rc", "--output_base=" + bootstrap, .. command]);
                try
                {
                    RunProcess(Bazel("build", "//:packages", "//:graph_runner", "--jobs=1", "--disk_cache=",
                        "--remote_cache=" + cache, "--remote_cache_async=false", "--remote_download_outputs=all", "--remote_upload_local_results=false",
                        "--repository_cache=" + Base + "/repository-cache", "--lockfile_mode=error", "--execution_log_json_file=" + trace), log);
                    Require(!RecoveryTools.GraphActions(trace, "MSBuildGraph", "MSBuildGraphRestore", "RuntimeNative").Any(),
                        "Acquisition must not build the managed/native graph");
                }
                finally { RunProcess(Bazel("shutdown")); }
            }, bootstrap);
            RemoveDirectory(bootstrap);
            Run("fstrim", ["/"]);
            return;
        }

        Directory.CreateDirectory(preparation);
        const string managed = preparation + "/managed", native = preparation + "/native";
        string workspace;
        if (config["preparedSha256"] is { } digest)
        {
            const string imported = preparation + "/imported";
            if (!Completed("import"))
            {
                RemoveDirectory(imported);
                Unpack(Host + "/prepared.tar.gz", digest.ToString(), imported);
                Complete("import");
            }
            workspace = imported + "/workspace";
        }
        else
        {
            const string source = Base + "/runtime.tar.gz", runner = Base + "/vstest.nupkg";
            Download(source, "https://codeload.github.com/dotnet/runtime/tar.gz/" + Commit, SourceSha256);
            Step("managed", log => Run(Combine(SdkRoot, "dotnet"), [typeof(Preparation).Assembly.Location,
                "downloaded", source, managed, "--slice=runtime-suites"], log: log), managed);
            Directory.CreateDirectory(native);
            var script = typeof(Preparation).Assembly.Location;
            Step("native", log => Run(Combine(SdkRoot, "dotnet"), [script, "native", source, native, "--ninja", "--jobs=4"], log: log), native + "/native");
            foreach (var name in new[] { "support", "host", "crypto", "compression" })
            {
                string folder = Combine(native, name == "support" ? "native_support" : name);
                Step("native-" + name, log => Run(Combine(SdkRoot, "dotnet"), [script, "native", "component", native + "/native", folder, name, "--ninja", "--jobs=4"], log: log), folder);
            }
            Download(runner, "https://api.nuget.org/v3-flatcontainer/microsoft.testplatform.cli/17.14.1/microsoft.testplatform.cli.17.14.1.nupkg",
                "3aabba2641a165f8274fbad94ed1c4e2a004877d37b2ddfab89962487f3dceab");
            workspace = preparation + "/workspace";
            Step("workspace", log =>
            {
                CopyTree(managed + "/workspace", workspace);
                Application(workspace, native, true, SdkRoot);
                Run("bash", [Combine(Root, "scripts/managed.sh"), "tests/graph_build/upstream/Qualification/Qualification.csproj", "suite",
                    workspace, runner, "--slice=pipelines", "--slice=collections", "--slice=threading", "--slice=filesystem", "--slice=sockets"], log: log);
            }, workspace);
        }

        Step("seed", log =>
        {
            string results = Evidence("seed");
            Run("bash", [Combine(Root, "scripts/managed.sh"), "tests/runtime/Measurement/Measurement.csproj", "recovered",
                workspace, results, "--phase=producer", "--output-base=" + seedBase, "--cache-url=" + cache,
                "--host-space-path=/host", "--test-cache=" + ((string?)config["testCache"] ?? "no")], log: log);
            File.Copy(Combine(results, "seed.json"), Base + "/seed.json", true);
        }, seedBase);
        const string inputs = Base + "/inputs.tar.gz", transfer = Base + "/transfer.json";
        if (!File.Exists(inputs))
        {
            File.Delete(inputs + ".partial");
            Pack(workspace, inputs + ".partial");
            File.Move(inputs + ".partial", inputs);
        }
        string inputsSha256 = Digest(inputs);
        if (File.Exists(transfer))
            Require((string?)Read(transfer)["inputsSha256"] == inputsSha256, "Changed transfer inputs");
        Write(transfer, new { inputsSha256 });
        if (Directory.Exists(managed))
            foreach (var path in Directory.EnumerateFiles(managed, "*.log").Append(managed + "/summary.json").Where(File.Exists))
                File.Copy(path, Base + "/evidence/preparation-" + GetFileName(path), true);
        RemoveDirectory(preparation);
        RemoveDirectory(seedBase);
        Run("fstrim", ["/"]);
        foreach (string directory in new[] { Combine(Root, ".cache"), Base + "/repository-cache", "/root/.cache/bazel" })
            RemoveDirectory(directory);
        Run("fstrim", ["/"]);
    }

    static void Download(string path, string url, string expected)
    {
        if (!File.Exists(path))
        {
            Run("curl", ["--fail", "--location", "--retry", "3", "--output", path + ".partial", url]);
            Require(Digest(path + ".partial") == expected, "Download digest differs: " + path);
            File.Move(path + ".partial", path);
        }
        Require(Digest(path) == expected, "Retained digest differs: " + path);
    }

    static void RemoveDirectory(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, true);
    }
}
