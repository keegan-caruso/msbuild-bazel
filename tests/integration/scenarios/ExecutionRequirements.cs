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
            load("@rules_msbuild//msbuild:worker.bzl", "debian_constraints")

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
            graph_restore_rule(name = "restore", runner = ":runner_payload", contract = "contract.json", srcs = ["App.csproj"])
            msbuild_graph_generated(name = "graph", restore = ":restore", runner = ":runner_payload", contract = "contract.json",
                srcs = select({"//conditions:default": ["App.csproj", "Source.cs"]}))
            """);

        var capabilities = BazelStdout("query", "kind(constraint_value, @rules_msbuild//msbuild:all)", "--lockfile_mode=off");
        foreach (var tier in new[] { "native_runtime", "source_build" })
            Check(!capabilities.Contains("//msbuild:debian13_" + tier), "Unexpected source capability in core: " + tier);

        const string workers = "--extra_execution_platforms=//:generic,@rules_msbuild//containers:managed_test_platform";
        var raw = BazelStdout("aquery", "mnemonic(\"MSBuild(Graph|GraphRestore|GraphBootstrap|Layout)\", set(//:graph //:restore //:tool_layout //:bootstrap))",
            "--output=jsonproto", "--lockfile_mode=off", workers);
        var graph = JsonNode.Parse(raw)!;
        var labels = graph["targets"]!.AsArray().ToDictionary(
            row => row!["id"]!.GetValue<int>(),
            row => row!["label"]!.GetValue<string>());
        var expectedInfo = new Dictionary<string, Dictionary<string, string>>
        {
            ["//:tool_layout"] = [],
            ["//:bootstrap"] = new() { ["block-network"] = "1" },
            ["//:restore"] = new() { ["block-network"] = "1" },
            ["//:graph"] = new() { ["block-network"] = "1" },
        };
        var seen = new HashSet<string>();
        foreach (var action in graph["actions"]!.AsArray())
        {
            var label = labels[action!["targetId"]!.GetValue<int>()];
            if (!expectedInfo.TryGetValue(label, out var want)) continue;
            var actual = (action["executionInfo"]?.AsArray() ?? []).ToDictionary(
                row => row!["key"]!.GetValue<string>(),
                row => row!["value"]!.GetValue<string>());
            Check(actual.Count == want.Count && want.All(kv => actual.TryGetValue(kv.Key, out var v) && v == kv.Value),
                $"Unexpected executionInfo for {label}: {JsonSerializer.Serialize(actual)}");
            seen.Add(label);
        }
        Check(seen.SetEquals(expectedInfo.Keys), $"Missing actions: {string.Join(", ", expectedInfo.Keys.Except(seen))}");
    }
}
