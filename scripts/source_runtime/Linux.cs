using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using static System.IO.Path;

internal sealed partial class RuntimeSetup
{
    void ValidateLinux()
    {
        Require(File.Exists(ManifestPath) && Digest(ManifestPath) == WorkerPin, "Use the pinned Debian 13 ARM64 worker");
        Require(MemoryKiB >= 7.5 * 1024 * 1024, "The full runtime graph needs an 8 GiB memory budget (RAM plus swap)");
        _ = Recipe;
    }

    // Persist acquisition options and cache policy for every nested Bazel invocation.
    string LinuxWrapper(string bazelisk, string? registry, string? repository, string? cache, bool readOnly)
    {
        var dist = Directory.CreateDirectory(Combine(Output, "downloads/nuget-dist")).FullName;
        List<string> options = ["--repo_env=CC=/usr/bin/clang-22", "--repo_env=CXX=/usr/bin/clang++-22", "--distdir=" + dist];
        if (registry != null) options.Add("--registry=" + registry);
        if (repository != null) options.Add("--repository_cache=" + repository);
        if (cache != null)
            options.AddRange(["--remote_cache=" + cache, "--remote_cache_async=false", "--remote_max_connections=8", "--remote_timeout=60s"]);
        var wrapper = Combine(Output, "bazelisk.sh");
        var header = $"#!/usr/bin/env bash\nset -euo pipefail\nbazelisk={Quote(bazelisk)}\nread_only={(readOnly ? 1 : 0)}\n" +
            $"options=({string.Join(" ", options.Select(Quote))})\n";
        File.WriteAllText(wrapper, header + File.ReadAllText(Combine(Root, "scripts/source_runtime/bazel-options.sh")));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(wrapper, (UnixFileMode)493);
        return wrapper;
    }

    string AcquireRuntime(string wrapper, Dictionary<string, string> env, string reports)
    {
        var source = Recipe["source"]!;
        string url = SourceArchive == null ? (string)source["url"]! : new Uri(SourceArchive).AbsoluteUri;
        var workspace = Directory.CreateDirectory(Combine(Output, "source-acquisition")).FullName;
        var outputBase = Combine(Output, "source-acquisition-bazel");
        File.WriteAllText(Combine(workspace, "MODULE.bazel"), $"""
            module(name="runtime_source_acquisition")
            http_file=use_repo_rule("@bazel_tools//tools/build_defs/repo:http.bzl","http_file")
            http_file(name="archive_0",url={JsonSerializer.Serialize(url)},sha256={source["sha256"]!.ToJsonString()},downloaded_file_path="runtime.tar.gz")

            """);
        File.WriteAllText(Combine(workspace, "BUILD.bazel"), "filegroup(name=\"source\",srcs=[\"@archive_0//file\"])\n");
        // cquery exposes repository inputs without needing an execroot symlink forest.
        var result = Run(["bash", "-c", "exec 2>\"$1\"; shift; exec \"$@\"", "acquire", Combine(reports, "source-acquisition.log"),
            wrapper, "--batch", "--nosystem_rc", "--nohome_rc", "--noworkspace_rc", "--output_base=" + outputBase,
            "cquery", "//:source", "--output=files"], workspace, env);
        var paths = result.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Require(paths.Length == 1 && paths[0].StartsWith("external/", StringComparison.Ordinal) &&
            !paths[0].Split('/').Contains("..") && GetFileName(paths[0]) == "runtime.tar.gz", "Unexpected Bazel repository artifact: " + result);
        // Bazel may link an entire repository into the output base.
        return Run(["realpath", "-e", Combine(outputBase, paths[0])]).TrimEnd('\r', '\n');
    }

    int Linux()
    {
        string[] prepare = ["bash", Combine(Root, "scripts/managed.sh"), PreparationProject];
        var prior = Saved?["identity"]?.AsObject();
        bool readOnly = CachePolicy(prior ?? Saved);
        if (RunApp || Test)
        {
            Require((bool?)Saved?["ready"] == true, "Complete setup first, using --resume after interruption");
            return Invoke([.. prepare, "linux-exec", Output, RunApp ? "run" : "test", .. Application],
                env: Saved!["environment"]!.Deserialize<Dictionary<string, string>>()!);
        }

        var options = Saved?["options"];
        string? registry = Registry ?? (string?)options?["registry"];
        string? repository = RepositoryCache ?? (string?)options?["repository_cache"];
        string? cache = CacheUrl ?? (string?)options?["cache_url"];
        var identity = JsonSerializer.SerializeToNode(new
        {
            workerSha256 = WorkerPin, bazelCacheReadOnly = readOnly, bazelVersion = Version, recipe = Recipe,
            rulesSha256 = RulesIdentity(), registry, cacheUrl = cache, repositoryCache = repository,
        });
        if (Saved != null)
        {
            Require(prior != null, "Missing Linux setup identity");
            if (!prior.ContainsKey("bazelCacheReadOnly")) prior["bazelCacheReadOnly"] = false;
            Require(JsonNode.DeepEquals(prior, identity), "Setup inputs changed; use a fresh output directory");
        }
        var state = Saved ?? new JsonObject
        {
            ["version"] = 1, ["kind"] = "linux-source-runtime", ["identity"] = identity, ["ready"] = false,
            ["completed"] = new JsonArray(), ["stages"] = new JsonArray(),
            ["options"] = new JsonObject
            {
                ["registry"] = registry, ["repository_cache"] = repository, ["cache_url"] = cache, ["host_space_path"] = HostSpacePath,
            },
        };
        Save(state);
        var reports = Directory.CreateDirectory(Combine(Output, "reports")).FullName;
        string sdk = SdkRoot, bazelisk = Bazelisk;
        var wrapper = LinuxWrapper(bazelisk, registry, repository, cache, readOnly);
        var env = new Dictionary<string, string>
        {
            ["RULES_MSBUILD_DOTNET_ROOT"] = sdk, ["RULES_MSBUILD_BAZELISK"] = wrapper,
            ["RULES_MSBUILD_BAZEL"] = wrapper, ["USE_BAZEL_VERSION"] = Version,
        };
        if (repository != null) env["RULES_MSBUILD_TEST_REPOSITORY_CACHE"] = repository;
        if ((Env("BAZELISK_HOME") ?? (string?)state["environment"]?["BAZELISK_HOME"]) is { } home)
            env["BAZELISK_HOME"] = home;
        state["bazelisk"] = bazelisk;
        state["bazelWrapperSha256"] = Digest(wrapper);
        state["environment"] = JsonSerializer.SerializeToNode(env);
        Save(state);

        var completed = state["completed"]!.AsArray();
        bool Completed(string stage) => completed.Any(value => (string?)value == stage);
        if (!Completed("tools"))
        {
            Console.WriteLine("Source runtime: tools");
            var timer = Stopwatch.StartNew();
            var sdkVersion = Run([Combine(sdk, "dotnet"), "--version"], Root, env).Trim();
            var bazelVersion = Run([wrapper, "--version"], Root, env).Trim();
            File.WriteAllLines(Combine(reports, "tools.log"), [sdkVersion, bazelVersion]);
            Require(sdkVersion == (string)Recipe["sdk"]!["version"]!, "Unexpected bootstrap SDK version: " + sdkVersion);
            Require(bazelVersion == "bazel " + Version || bazelVersion == "bazel " + Version + "- (@non-git)",
                "Unexpected Bazel version: " + bazelVersion);
            state["stages"]!.AsArray().Add(new JsonObject { ["name"] = "tools", ["seconds"] = timer.Elapsed.TotalSeconds });
            completed.Add("tools");
            Save(state);
        }
        var archive = AcquireRuntime(wrapper, env, reports);
        if (!Completed("native"))
        {
            var native = Combine(Output, "native");
            if (Directory.Exists(native))
            {
                Require(Saved != null && new DirectoryInfo(native).LinkTarget == null &&
                    Directory.EnumerateFileSystemEntries(native).All(path => GetFileName(path) == "inputs.json"),
                    "Expected only interrupted native declarations on resume");
                File.Delete(Combine(native, "inputs.json"));
                Directory.Delete(native);
            }
            int status = Invoke([.. prepare, "native-inputs", archive, native, "arm64"], env: env);
            if (status != 0) return status;
            completed.Add("native");
            Save(state);
        }
        // The preparation driver checkpoints every subsequent stage under the same setup lock.
        List<string> command = [.. prepare, "linux-setup", Output, archive, "arm64"];
        if (Saved != null) command.Add("--resume");
        int code = Invoke(command, env: env);
        if (code != 0) return code;
        WriteLauncher("source");
        Console.WriteLine("Ready. Run: bash " + Quote(Combine(Output, "run.sh")) + " --describe-runtime");
        return 0;
    }
}
