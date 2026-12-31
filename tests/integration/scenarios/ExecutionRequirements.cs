internal sealed partial class Scenario
{
    private void ExecutionRequirements()
    {
        // Bazelisk can report a first-run download on stderr.
        var version = Invoke(Env("BIT_BAZEL_BINARY"), ["--version"], stdoutOnly: true).Trim();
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
            load("@rules_msbuild//msbuild:toolchain.bzl", "msbuild_toolchain")

            filegroup(name = "sdk_files", srcs = ["sdk/dotnet", "sdk/sdk.txt"])
            filegroup(name = "runner_payload", srcs = ["Runner.dll"])

            msbuild_toolchain(
                name = "fake_sdk",
                dotnet = "sdk/dotnet",
                frameworks = ["Microsoft.NETCore.App"],
                integrity = "mock",
                runner = "Runner.dll",
                runtime_identifier = "linux-arm64",
                runtime_version = "11.0.0",
                sdk = ":sdk_files",
            )

            toolchain(
                name = "toolchain",
                toolchain = ":fake_sdk",
                toolchain_type = "@rules_msbuild//msbuild:toolchain_type",
            )

            msbuild_graph_runner(name = "bootstrap")
            msbuild_layout(name = "tool_layout", paths = {"Runner.dll": "Tasks.dll"})
            graph_restore_rule(
                name = "restore",
                runner = ":runner_payload",
                contract = "contract.json",
                srcs = ["App.csproj"],
            )
            msbuild_graph_generated(
                restore = ":restore",
                name = "graph",
                runner = ":runner_payload",
                contract = "contract.json",
                srcs = select({"//conditions:default": ["App.csproj", "Source.cs"]}),
            )
            """);

        var raw = BazelStdout("aquery", "mnemonic(\"MSBuild(Graph|GraphRestore|GraphBootstrap|Layout)\", set(//:graph //:restore //:tool_layout //:bootstrap))",
            "--output=jsonproto", "--lockfile_mode=off");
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

        // Retired options fail during macro expansion, before analysis_test can run.
        var retired = Path.Combine(Scratch, "retired");
        Write(Path.Combine(retired, "REPO.bazel"), "");
        Write(Path.Combine(retired, "BUILD.bazel"), """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_contract")
            msbuild_contract(name = "contract", projects = ["App.csproj"])
            """);
        Contains(Fails("query", "@retired//:contract", "--inject_repository=retired=" + retired, "--lockfile_mode=off"),
            "msbuild_contract requires a complete srcs workspace snapshot");
        foreach (var (macro, option, defaultValue) in new[]
        {
            ("msbuild_graph", "cache_restore", "False"),
            ("msbuild_sync", "qualification", "\"auto\""),
            ("msbuild_workspace", "tests", "[]"),
        })
        {
            string project = macro switch
            {
                "msbuild_workspace" => "project = \"App.csproj\", ",
                "msbuild_graph" => "contract = \"contract.json\", ",
                _ => "",
            };
            Write(Path.Combine(retired, "BUILD.bazel"), $$"""
                load("@rules_msbuild//msbuild:defs.bzl", "{{macro}}")
                {{macro}}(name = "probe", {{project}}{{option}} = select({"//conditions:default": {{defaultValue}},}))
                """);
            Contains(Fails("query", "@retired//:probe", "--inject_repository=retired=" + retired, "--lockfile_mode=off"),
                option + " must be known during macro expansion and cannot use select()");
        }
        foreach (var option in new[] { "entry_projects", "project_inputs", "restore" })
        {
            Write(Path.Combine(retired, "BUILD.bazel"), $$"""
                load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph")
                msbuild_graph(name = "probe", contract = "contract.json", {{option}} = None)
                """);
            Contains(Fails("query", "@retired//:probe", "--inject_repository=retired=" + retired, "--lockfile_mode=off"),
                "msbuild_graph does not accept " + option);
        }
        foreach (var option in new[] { "qualification_cache", "seed_build_cache", "contract_only", "package_build", "resolve_references", "infer_references", "compile_membership" })
        {
            foreach (var flag in new[] { "True", "False" })
            {
                Write(Path.Combine(retired, "BUILD.bazel"),
                    "load(\"@rules_msbuild//msbuild:defs.bzl\", \"msbuild_sync\")\n" +
                    $"msbuild_sync(name = \"sync\", projects = [\"App.csproj\"], {option} = {flag})\n");
                Contains(Fails("query", "@retired//:sync", "--inject_repository=retired=" + retired, "--lockfile_mode=off"),
                    option + " was retired");
            }
        }
    }
}
