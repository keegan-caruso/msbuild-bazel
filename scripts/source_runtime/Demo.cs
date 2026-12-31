using System.Net;
using System.Text.Json.Nodes;
using static System.IO.Path;

internal sealed partial class RuntimeSetup
{
    const string DemoCacheImage = "docker.io/buchgr/bazel-remote-cache@sha256:10285c1183e606679eb450b725c2495c055a45eb532a6c80f6b6f9771f6d2f67";

    void ValidateDemo()
    {
        Require(!BodyEdit || DemoRun != null, "--body-edit requires --run");
        Require(!ArchiveProducer || (DemoRun == null && !Resume && Image == null && CacheUrl == null &&
            PreparedInputs == null && PreparedSha256 == null && TestCache == null),
            "--archive-producer cannot be combined with setup or run options");
        Require(TestCache is null or "yes" or "no", "--test-cache expects yes or no");
        Require((PreparedInputs == null) == (PreparedSha256 == null), "Supply checkpoint and SHA-256 together");
        if (PreparedInputs != null)
            Require(Digest(PreparedInputs) == PreparedSha256, "Invalid prepared checkpoint digest");
    }

    JsonObject NewDemo()
    {
        string id = Guid.NewGuid().ToString("N")[..10];
        string prefix = "msbuild-runtime-demo-" + id;
        return new JsonObject
        {
            ["version"] = 1, ["kind"] = "runtime-demo", ["id"] = id, ["bazelVersion"] = Version,
            ["sourceIdentity"] = RulesIdentity(), ["cacheImage"] = DemoCacheImage,
            ["producer"] = prefix + "-producer", ["consumer"] = prefix + "-consumer",
            ["cache"] = CacheUrl == null ? prefix + "-cache" : null,
            ["options"] = new JsonObject
            {
                ["image"] = Image, ["cacheUrl"] = CacheUrl, ["preparedSha256"] = PreparedSha256, ["testCache"] = TestCache ?? "yes"
            },
            ["completed"] = new JsonArray(), ["ready"] = false
        };
    }

    string CheckpointDigest()
    {
        string hash = Digest(Combine(Output, "inputs.tar.gz"));
        Require(hash == (string?)Read(Combine(Output, "transfer.json"))["inputsSha256"], "Input checkpoint changed");
        return hash;
    }

    JsonObject DemoTransfer(JsonObject state)
    {
        Require((bool)state["ready"]! && state["completed"]!.AsArray().Any(s => (string?)s == "transfer"),
            "Complete setup before archiving its producer");
        string rules = Digest(Combine(Output, "rules.tar"));
        Require(rules == (string?)state["rulesSha256"], "Frozen rules archive changed");
        return new JsonObject
        {
            ["producer"] = (string)state["producer"]!, ["image"] = (string)state["image"]!,
            ["rulesSha256"] = rules, ["inputsSha256"] = CheckpointDigest(), ["seedSha256"] = Digest(Combine(Output, "seed.json"))
        };
    }

    static string DemoImage(JsonObject state, string role) =>
        role == "cache" ? (string?)state["cacheImage"] ?? DemoCacheImage : (string)state["image"]!;

    static void VerifyDemoContainer(JsonObject state, string role, JsonObject row)
    {
        var config = row["configuration"]!;
        Require((string?)state["id"] is { Length: > 0 } id && (string?)state[role] == $"msbuild-runtime-demo-{id}-{role}" &&
            (string?)config["labels"]?["rules-msbuild.demo"] == id,
            role + " ownership differs");
        Require((string?)config["image"]?["descriptor"]?["digest"] == DemoImage(state, role).Split('@')[1], role + " image differs");
    }

    void VerifyProducer(JsonObject state)
    {
        string producer = (string)state["producer"]!;
        var row = Inspect(producer);
        if (state["producerArchive"] != null)
            Require(JsonNode.DeepEquals(state["producerArchive"], DemoTransfer(state)), "Archived producer inputs changed");
        if (row == null)
        {
            Require(state["producerArchive"] != null, "Producer missing without a verified archive. Use --archive-producer before deletion.");
            return;
        }
        VerifyDemoContainer(state, "producer", row);
        Require((string?)row["status"]?["state"] == "stopped", "Stop this setup's producer before running the consumer");
        if (ArchiveProducer)
        {
            // Keep deletion retryable even when the host loses the container CLI response.
            state["producerArchive"] ??= DemoTransfer(state);
            Save(state);
            Run(["container", "delete", producer]);
        }
    }

    string StartDemoContainer(JsonObject state, string role, bool create)
    {
        string name = (string)state[role]!;
        if (Inspect(name) is { } row)
        {
            VerifyDemoContainer(state, role, row);
            if ((string?)row["status"]?["state"] != "running") Run(["container", "start", name]);
            return name;
        }
        Require(create, role + " ownership differs");
        bool cache = role == "cache";
        string memory = role switch { "cache" => "1G", "producer" => "8G", _ => "6G" };
        List<string> command = ["container", "run", "-d", "--arch", "arm64", "--name", name, "--cpus", cache ? "2" : "4",
            "--memory", memory, "--label", "rules-msbuild.demo=" + state["id"]];
        if (cache)
            command.AddRange(["--user", "0", DemoImage(state, role), "--http_address=:8080", "--dir=/data", "--max_size=16"]);
        else
            command.AddRange(["--init", "--cap-add", "SYS_ADMIN", "--masked-path", "NONE", "--read-only-path", "NONE",
                "--volume", Output + ":/host:ro", DemoImage(state, role), "sleep", "infinity"]);
        Run(command);
        return name;
    }

    string? DemoCacheAddress(JsonObject state, bool create)
    {
        if (state["cache"] == null) return null;
        string name = StartDemoContainer(state, "cache", create);
        string address = (string)Inspect(name)!["status"]!["networks"]![0]!["ipv4Address"]!;
        return IPAddress.Parse(address.Split('/')[0]).ToString();
    }

    void MapDemoCache(string name, string? address)
    {
        if (address == null) return;
        // Keep the action environment stable when the cache guest receives a new IP.
        const string update = """
            hosts=$(awk '!/# rules-msbuild-runtime-demo$/' /etc/hosts)
            printf '%s\n%s runtime-demo-cache # rules-msbuild-runtime-demo\n' "$hosts" "$1" > /etc/hosts
            """;
        Run(["container", "exec", name, "bash", "-ec", update, "map-cache", address]);
    }

    int OperateDemo(JsonObject state)
    {
        Require((bool)state["ready"]!, "Setup has not completed; rerun with --resume");
        VerifyProducer(state);
        if (ArchiveProducer)
        {
            Console.WriteLine("Producer archived and deleted. Keep this setup directory for consumer runs.");
            return 0;
        }
        string policy = TestCache ?? (string?)state["options"]!["testCache"] ?? "no";
        var seed = Read(Combine(Output, "seed.json"));
        Require(policy != "yes" || (string?)seed["testCachePolicy"] == "yes",
            "This setup did not seed cached tests; create a fresh setup with --test-cache=yes");
        var address = DemoCacheAddress(state, create: false);
        var name = StartDemoContainer(state, "consumer", create: false);
        MapDemoCache(name, address);
        List<string> command = ["container", "exec", name, "bash", "/demo/rehearse.sh", DemoRun!];
        // Older frozen guests always execute tests and do not accept a cache option.
        if (seed.ContainsKey("testCachePolicy")) command.Add("--test-cache=" + policy);
        if (BodyEdit) command.Add("--body-edit");
        else if (policy == "yes") command.Add("--require-test-recovery");
        return Invoke(command);
    }

    int Demo()
    {
        if (DemoRun != null || ArchiveProducer) return OperateDemo(Saved!);
        var state = Saved ?? NewDemo();
        var options = state["options"]!;
        Require((Image == null || Image == (string?)options["image"]) &&
            (CacheUrl == null || CacheUrl == (string?)options["cacheUrl"]) &&
            (PreparedSha256 == null || PreparedSha256 == (string?)options["preparedSha256"]), "Setup options changed. Use a fresh output.");
        Require(TestCache == null || TestCache == ((string?)options["testCache"] ?? "no"), "Setup test policy changed. Use a fresh output.");
        Save(state);
        if (state["rulesSha256"] == null)
        {
            state["rulesSha256"] = Snapshot();
            Save(state);
        }
        else Require(Digest(Combine(Output, "rules.tar")) == (string)state["rulesSha256"]!, "Frozen rules archive changed");
        if (state["producerArchive"] != null) VerifyProducer(state);
        if ((string?)options["preparedSha256"] is { } hash)
        {
            string prepared = Combine(Output, "prepared.tar.gz");
            StageSource(prepared, hash, PreparedInputs ?? prepared);
        }

        var completed = state["completed"]!.AsArray();
        void Stage(string name, Action action)
        {
            if (completed.Any(item => (string?)item == name)) return;
            Console.WriteLine("Setup: " + name);
            action();
            completed.Add(name);
            Save(state);
        }

        Stage("image", () => state["image"] = (string?)options["image"] ??
            BuildImage("rules-msbuild-runtime-demo:" + state["id"], "image-build.log"));
        var address = DemoCacheAddress(state, create: true);
        state["cacheUrl"] = (string?)options["cacheUrl"] ?? "http://runtime-demo-cache:8080";
        Save(state);

        var config = new JsonObject();
        foreach (string key in new[] { "bazelVersion", "rulesSha256", "image", "cacheUrl" }) config[key] = state[key]!.DeepClone();
        foreach (string key in new[] { "preparedSha256", "testCache" })
            if (options.AsObject().ContainsKey(key)) config[key] = options[key]?.DeepClone();
        void Install(string role)
        {
            string name = StartDemoContainer(state, role, create: true);
            MapDemoCache(name, address);
            Run(["container", "exec", name, "mkdir", "-p", "/demo/rules"]);
            Run(["container", "exec", name, "tar", "-xf", "/host/rules.tar", "-C", "/demo/rules"]);
            string file = Combine(Output, role + "-config.json");
            Write(file, config);
            Run(["container", "cp", file, name + ":/demo/config.json"]);
            Run(["container", "cp", name + ":/etc/rules-msbuild-toolchain.json", Combine(Output, name + "-toolchain.json")]);
            Run(["container", "exec", name, "bash", "/demo/rules/scripts/managed.sh", PreparationProject, "demo", role],
                log: Combine(Output, role + ".log"));
        }

        Stage("producer", () => Install("producer"));
        string producer = (string)state["producer"]!;
        string? inputs = null;
        Stage("transfer", () =>
        {
            foreach (string file in new[] { "seed.json", "inputs.tar.gz", "transfer.json" })
                Run(["container", "cp", producer + ":/demo/" + file, Combine(Output, file)]);
            inputs = CheckpointDigest();
        });
        if (Inspect(producer) is { } row)
        {
            VerifyDemoContainer(state, "producer", row);
            if ((string?)row["status"]?["state"] == "running") Run(["container", "stop", producer]);
        }
        Stage("consumer", () =>
        {
            config["inputsSha256"] = inputs ?? CheckpointDigest();
            Install("consumer");
            string script = Combine(Output, "guest-run.sh");
            File.WriteAllText(script, $$"""
                #!/usr/bin/env bash
                set -euo pipefail
                export USE_BAZEL_VERSION={{Quote((string)state["bazelVersion"]!)}}
                export RULES_MSBUILD_TEST_REPOSITORY_CACHE=/demo/repository-cache
                exec bash /demo/rules/tests/graph_build/upstream/runtime_ci_demo.sh /demo/consumer/workspace /demo/seed.json "$1" {{Quote((string)state["cacheUrl"]!)}} /host "${@:2}"
                """ + "\n");
            Run(["container", "cp", script, state["consumer"] + ":/demo/rehearse.sh"]);
        });
        WriteLauncher("demo");
        state["ready"] = true;
        Save(state);
        Console.WriteLine("Ready. Consumer and cache retained.\nRun: bash " + Quote(Combine(Output, "run.sh")) + " /tmp/runtime-demo-1");
        return 0;
    }
}
