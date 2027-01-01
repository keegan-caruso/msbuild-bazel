internal sealed partial class Scenario
{
    public void ExecutionRequirements()
    {
        var version = BazelVersion();
        var pinned = Env("USE_BAZEL_VERSION") is { Length: > 0 } value ? value : Read(Rules + "/.bazelversion").Trim();
        var expectedVersion = "bazel " + pinned;
        Check(version == expectedVersion || version == expectedVersion + "- (@non-git)",
            $"Unexpected Bazel version: {version} (expected {expectedVersion})");

        Write(ModuleFile, """
            module(name = "execution_requirements_probe")
            bazel_dep(name = "platforms", version = "1.1.0")
            bazel_dep(name = "rules_msbuild", version = "0.0.0")
            local_path_override(module_name = "rules_msbuild", path = "../msbuild-bazel")
            register_toolchains("//:toolchain")
            """);
        Write("sdk/dotnet", "#!/bin/sh\nexit 1\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode("sdk/dotnet", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Write("sdk/sdk.txt", "mock\n");
        Write("Runner.dll", "mock\n");
        Write("App.csproj", "<Project />\n");
        Write("Source.cs", "// mock\n");
        Write("contract.json", "{}\n");
        Write(BuildFile, """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_layout")
            load("@rules_msbuild//msbuild:graph.bzl", "graph_restore_rule", "msbuild_graph_generated", "msbuild_graph_runner")
            load("@rules_msbuild//msbuild/testing:defs.bzl", "sdk_fixture")
            load("@rules_msbuild//msbuild:toolchain.bzl", "msbuild_toolchain")
            load("@rules_msbuild//msbuild/source_native:native_action.bzl", "native_runtime")
            load("@rules_msbuild//msbuild/source_sdk:source_action.bzl", "source_sdk")
            load("@rules_msbuild//msbuild/source_native:worker.bzl", "debian_constraints")

            # Match the worker ABI without granting any worker capabilities.
            platform(name = "generic", constraint_values = debian_constraints("linux-arm64"))
            sdk_fixture(name = "sdk_files", dotnet = "sdk/dotnet", srcs = ["sdk/dotnet", "sdk/sdk.txt"])
            filegroup(name = "runner_payload", srcs = ["Runner.dll"])

            msbuild_toolchain(name = "fake_sdk", dotnet = "sdk/dotnet", frameworks = ["Microsoft.NETCore.App"],
                integrity = "mock", runner = "Runner.dll", runtime_identifier = "linux-arm64",
                runtime_version = "11.0.0", sdk = ":sdk_files_components")
            toolchain(name = "toolchain", toolchain = ":fake_sdk", toolchain_type = "@rules_msbuild//msbuild:toolchain_type")
            msbuild_graph_runner(name = "bootstrap")
            msbuild_layout(name = "tool_layout", paths = {"Runner.dll": "Tasks.dll"})
            native_runtime(name = "native", source_archive = "sdk/sdk.txt", script = "Source.cs")
            source_sdk(name = "full", sources = "sdk/sdk.txt", bootstrap = "Runner.dll")
            source_sdk(name = "split", sources = "sdk/sdk.txt", bootstrap = "Runner.dll", split_fsharp = True,
                stages = ["@rules_msbuild//msbuild/source_sdk:runtime.sh", "@rules_msbuild//msbuild/source_sdk:compiler.sh"])
            native_runtime(name = "native_x64", rid = "linux-x64", source_archive = "sdk/sdk.txt", script = "Source.cs")
            source_sdk(name = "full_x64", rid = "linux-x64", sources = "sdk/sdk.txt", bootstrap = "Runner.dll")
            graph_restore_rule(name = "restore", runner = ":runner_payload", contract = "contract.json", srcs = ["App.csproj"])
            msbuild_graph_generated(name = "graph", restore = ":restore", runner = ":runner_payload", contract = "contract.json",
                srcs = select({"//conditions:default": ["App.csproj", "Source.cs"]}))
            """);

        var capabilities = BazelStdout("query",
            "kind(constraint_value, @rules_msbuild//msbuild:all + @rules_msbuild//msbuild/source_native:all)", "--lockfile_mode=off");
        foreach (var tier in new[] { "native_runtime", "source_build" })
        {
            Contains(capabilities, "//msbuild/source_native:debian13_" + tier);
            Check(!capabilities.Contains("//msbuild:debian13_" + tier), "Unexpected source capability in core: " + tier);
        }

        const string generic = "--extra_execution_platforms=//:generic";
        foreach (var label in new[] { "//:native", "//:full" })
            Contains(Fails("aquery", label, generic, "--lockfile_mode=off"), "While resolving toolchains for target " + label);

        const string managedTest = generic + ",@rules_msbuild//msbuild/source_native:managed_test_platform";
        Contains(Fails("aquery", "//:native", managedTest, "--lockfile_mode=off"), "While resolving toolchains for target //:native");

        const string native = managedTest + ",@rules_msbuild//msbuild/source_native:native_runtime_platform";
        Contains(Fails("aquery", "//:full", native, "--lockfile_mode=off"), "While resolving toolchains for target //:full");

        const string armWorkers = native + ",@rules_msbuild//msbuild/source_native:source_build_platform";
        Contains(Fails("aquery", "//:full_x64", armWorkers, "--lockfile_mode=off"), "While resolving toolchains for target //:full_x64");
        const string workers = armWorkers + ",@rules_msbuild//msbuild/source_native:native_runtime_x64_platform" +
            ",@rules_msbuild//msbuild/source_native:source_build_x64_platform";
        var raw = BazelStdout("aquery", "mnemonic(\"MSBuild(Graph|GraphRestore|GraphBootstrap|Layout)|RuntimeNative|SourceSdk(Build|Component.*|Assemble)\", set(//:graph //:restore //:tool_layout //:bootstrap //:native //:full //:split //:native_x64 //:full_x64))",
            "--output=jsonproto", "--lockfile_mode=off", workers);
        var graph = JsonNode.Parse(raw)!;
        var labels = graph["targets"]!.AsArray().ToDictionary(
            row => row!["id"]!.GetValue<int>(),
            row => row!["label"]!.GetValue<string>());
        var worker = new Dictionary<string, string>
        {
            ["block-network"] = "1",
            ["rules-msbuild-worker"] = "native_runtime_worker",
            ["rules-msbuild-arch"] = "arm64",
            ["rules-msbuild-lock"] = Read(Rules + "/msbuild/source_native/debian-trixie.sha256").Trim(),
        };
        var sdkWorker = new Dictionary<string, string>(worker)
        {
            ["rules-msbuild-worker"] = "source_build_worker_v2",
            ["cpu_count"] = "1",
        };
        var expectedInfo = new Dictionary<string, Dictionary<string, string>>
        {
            ["//:full"] = sdkWorker,
            ["//:split"] = sdkWorker,
            ["//:full_x64"] = new(sdkWorker) { ["rules-msbuild-arch"] = "amd64" },
            ["//:native_x64"] = new(worker) { ["rules-msbuild-arch"] = "amd64" },
            ["//:native"] = worker,
            ["//:tool_layout"] = [],
            ["//:bootstrap"] = new() { ["block-network"] = "1" },
            ["//:restore"] = new() { ["block-network"] = "1" },
            ["//:graph"] = new() { ["block-network"] = "1" },
        };
        var seen = new HashSet<string>();
        var sdkActions = new HashSet<string>();
        foreach (var action in graph["actions"]!.AsArray())
        {
            var label = labels[action!["targetId"]!.GetValue<int>()];
            if (!expectedInfo.TryGetValue(label, out var want)) continue;
            var actual = (action["executionInfo"]?.AsArray() ?? []).ToDictionary(
                row => row!["key"]!.GetValue<string>(),
                row => row!["value"]!.GetValue<string>());
            Check(actual.Count == want.Count && want.All(kv => actual.TryGetValue(kv.Key, out var v) && v == kv.Value),
                $"Unexpected executionInfo for {label}: {JsonSerializer.Serialize(actual)}");
            if (want.TryGetValue("rules-msbuild-worker", out var tier))
            {
                var suffix = want["rules-msbuild-arch"] == "amd64" ? "_x64" : "";
                var platform = tier == "native_runtime_worker" ? "native_runtime" : "source_build";
                Contains(action["executionPlatform"]!.ToString(), $"//msbuild/source_native:{platform}{suffix}_platform");
                var temp = action["environmentVariables"]!.AsArray().SingleOrDefault(row => row!["key"]!.ToString() == "TMPDIR");
                Check(temp?["value"]?.ToString() == (tier == "native_runtime_worker" ? null : "/tmp"), $"Unexpected TMPDIR for {label}");
                var args = action["arguments"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray();
                var index = Array.FindIndex(args, a => a.EndsWith("/msbuild/source_native/build.sh", StringComparison.Ordinal));
                Check(index >= 0 && args[index + 1].EndsWith("/msbuild/source_native/debian-trixie.sha256", StringComparison.Ordinal)
                    && args[index + 2] == "/etc/rules-msbuild-toolchain.json" && args[index + 3] == "sdk/sdk.txt",
                    "Unexpected worker inputs: " + string.Join(" ", args));
                if (tier == "native_runtime_worker")
                {
                    Check(args[index + 4].EndsWith($"/{label[3..]}.generated/runtime.tar", StringComparison.Ordinal)
                        && args[index + 5] == "runtime" && args[index + 6] == "Source.cs", "Unexpected runtime recipe");
                }
                else
                {
                    Check(args[index + 5] == "sdk" && args[index + 6] == "Runner.dll", "Unexpected SDK bootstrap");
                    sdkActions.Add(action["mnemonic"]!.GetValue<string>());
                }
            }
            seen.Add(label);
        }
        Check(seen.SetEquals(expectedInfo.Keys), $"Missing actions: {string.Join(", ", expectedInfo.Keys.Except(seen))}");

        Check(sdkActions.SetEquals(["SourceSdkBuild", "SourceSdkComponentRuntime", "SourceSdkComponentCompiler",
            "SourceSdkComponentAspnetcore", "SourceSdkComponentFsharp", "SourceSdkAssemble"]), "Unexpected VMR actions: " + string.Join(", ", sdkActions));
    }
}
