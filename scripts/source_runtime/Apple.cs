using System.Net;
using System.Text.Json.Nodes;
using static System.IO.Path;

internal sealed partial class RuntimeSetup
{
    const string RelaySocket = "/var/host-services/shared-cache.sock";
    const string WorkerLabel = "rules-msbuild.source-runtime";
    const string GuestSetup = "/source-runtime/rules/scripts/setup-source-runtime.sh";
    const string GuestOutput = "/source-runtime/work";

    void ValidateApple()
    {
        if (SourceArchive != null) _ = Recipe;
        AppleSocket(CacheUrl);
    }

    string? AppleSocket(string? url)
    {
        string? socket = (string?)Saved?["cacheSocket"];
        if (Environment.GetEnvironmentVariable("RULES_MSBUILD_SHARED_CACHE_SOCKET") is { Length: > 0 } value)
        {
            if (value.StartsWith("~/", StringComparison.Ordinal))
                value = Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), value[2..]);
            var supplied = GetFullPath(value);
            if (File.Exists(supplied)) supplied = Run(["realpath", supplied]).TrimEnd('\r', '\n');
            Require(Saved == null || supplied == socket, "Shared cache socket changed; use a fresh directory");
            socket = supplied;
        }
        if (socket == null) return null;
        Require(Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.Host.Length > 0 &&
            uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 && !IPAddress.TryParse(uri.Host, out _) &&
            uri.Host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-'), "Relay requires HTTPS with a DNS hostname and no credentials");
        Require(Invoke(["/bin/test", "-S", socket]) == 0, "Shared cache relay requires an existing host UNIX socket");
        return socket;
    }

    int AppleMemory()
    {
        if (Saved == null) return WorkerMemory ?? 8;
        int memory = 8;
        if (Saved.TryGetPropertyValue("workerMemoryGiB", out var node))
            Require(node is JsonValue value && value.TryGetValue(out memory) && memory > 0, "Invalid saved worker memory");
        Require(WorkerMemory == null || WorkerMemory == memory, "Worker memory changed; use a fresh directory");
        return memory;
    }

    void AppleWorker(JsonObject state, int memory, string? socket, bool create)
    {
        string worker = (string)state["worker"]!, image = (string)state["image"]!, id = (string)state["id"]!;
        Require(!string.IsNullOrEmpty(id) && worker == "msbuild-source-runtime-" + id, "Source-runtime worker ownership differs");
        ValidateImage(image);
        var row = Inspect(worker);
        if (row == null && create)
        {
            string[] mount = socket == null ? [] : ["--volume", socket + ":" + RelaySocket];
            Run(["container", "run", "-d", "--init", "--arch", "arm64", "--name", worker, "--cpus", "4", "--memory", memory + "G",
                "--cap-add", "SYS_ADMIN", "--masked-path", "NONE", "--read-only-path", "NONE", "--label", WorkerLabel + "=" + id,
                "--volume", Output + ":/host:ro", .. mount, image, "sleep", "infinity"]);
            return;
        }
        var config = row?["configuration"];
        Require(config != null && (string?)config["labels"]?[WorkerLabel] == id, "Source-runtime worker is missing or has different ownership");
        Require((string?)config["image"]?["descriptor"]?["digest"] == image[(image.LastIndexOf('@') + 1)..], "Source-runtime worker image differs from setup");
        Require((long?)config["resources"]?["memoryInBytes"] == (long)memory << 30, "Source-runtime worker memory differs from setup");
        if (socket != null)
        {
            var mounts = config["mounts"]?.AsArray().Where(m => (string?)m?["destination"] == RelaySocket).ToArray();
            Require(mounts is [var mount] && (string?)mount?["source"] == socket, "Source-runtime worker shared cache socket mount differs from setup");
        }
        if ((string?)row!["status"]?["state"] != "running") Run(["container", "start", worker]);
    }

    int Apple()
    {
        bool operate = RunApp || Test;
        if (operate)
            Require((bool?)Saved?["ready"] == true, "Complete setup with --resume before running the app");
        else if (Saved != null)
        {
            Require((Image == null || Image == (string?)Saved["requestedImage"]) &&
                (CacheUrl == null || CacheUrl == (string?)Saved["cacheUrl"]), "Setup options changed; use a fresh directory");
            Require(Digest(Combine(Output, "rules.tar")) == (string?)Saved["rulesSha256"], "Frozen source-runtime rules changed");
        }
        int memory = AppleMemory();
        bool readOnly = CachePolicy(Saved);
        string? cache = Saved == null ? CacheUrl : (string?)Saved["cacheUrl"];
        string? socket = AppleSocket(cache);
        var state = Saved;
        if (state == null)
        {
            string id = Guid.NewGuid().ToString("N")[..10];
            state = new JsonObject
            {
                ["version"] = 1, ["kind"] = "apple-source-runtime", ["bazelVersion"] = Version,
                ["id"] = id, ["worker"] = "msbuild-source-runtime-" + id, ["requestedImage"] = Image,
                ["cacheUrl"] = cache, ["cacheSocket"] = socket, ["workerMemoryGiB"] = memory,
                ["bazelCacheReadOnly"] = readOnly, ["sourceIdentity"] = RulesIdentity(), ["rulesSha256"] = Snapshot(), ["ready"] = false,
            };
            Save(state);
        }
        if (!operate)
        {
            FreezeRules();
            if (state["image"] == null)
            {
                state["image"] = (string?)state["requestedImage"] ?? BuildImage("rules-msbuild-source-runtime:" + state["id"], "image.log");
                Save(state);
            }
        }
        AppleWorker(state, memory, socket, create: !operate);
        string worker = (string)state["worker"]!;
        void GuestScript(string name, string argument)
        {
            string script = File.ReadAllText(Combine(Root, "scripts/source_runtime", name + ".sh"));
            Run(["container", "exec", worker, "sh", "-c", script, name, argument]);
        }
        if (!operate) GuestScript("extract-rules", (string)state["rulesSha256"]!);
        if (socket != null) GuestScript("relay", cache!);

        string[] policy = readOnly ? ["--bazel-cache-read-only"] : [];
        // Older workers keep their own launcher in the frozen rules snapshot.
        string frozen = Combine(Output, "rules/scripts/setup-source-runtime.sh");
        bool legacy = !File.Exists(frozen) && File.Exists(ChangeExtension(frozen, ".py"));
        string[] setup = legacy ? ["python3", ChangeExtension(GuestSetup, ".py")] : ["bash", GuestSetup];
        if (operate)
        {
            string[] tail = Application.Length == 0 ? [] : ["--", .. Application];
            return Invoke(["container", "exec", worker, .. setup,
                GuestOutput, Test ? "--test" : "--run", .. policy, .. tail]);
        }

        List<string> command = ["container", "exec", "--env", "USE_BAZEL_VERSION=" + state["bazelVersion"], worker,
            .. setup, GuestOutput, "--host-space-path=/host", .. policy];
        if (cache != null) command.Add("--cache-url=" + cache);
        if (SourceArchive != null)
        {
            StageSource(Combine(Output, "runtime-source.tar.gz"), (string)Recipe["source"]!["sha256"]!, SourceArchive);
            state["suppliedSource"] = true;
            Save(state);
        }
        if ((bool?)state["suppliedSource"] == true) command.Add("--source-archive=/host/runtime-source.tar.gz");
        // The guest resumes matching owned state automatically. A host retry
        // may still be the first invocation inside a newly created worker.
        string log = Combine(Output, "setup.log");
        Console.WriteLine($"Source runtime: prepare, build and verify the app (log: {log})");
        Run(command, log: log, progress: true);
        string package = Combine(Output, "runtime-linux-arm64.tar.gz");
        string partial = ChangeExtension(package, ".partial");
        Run(["container", "cp", worker + ":" + GuestOutput + "/runtime-linux-arm64.tar.gz", partial]);
        File.Move(partial, package, true);
        state["archive"] = package;
        state["ready"] = true;
        Save(state);
        WriteLauncher("source");
        Console.WriteLine("Runtime package: " + package);
        Console.WriteLine("Ready. Run: bash " + Quote(Combine(Output, "run.sh")) + " --describe-runtime");
        return 0;
    }
}
