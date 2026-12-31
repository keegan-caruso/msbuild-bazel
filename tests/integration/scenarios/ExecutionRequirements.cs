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
            load("@rules_msbuild//msbuild/source_native:native_action.bzl", "native_runtime")
            load("@rules_msbuild//msbuild/source_sdk:source_action.bzl", "source_sdk")

            platform(name = "generic", constraint_values = ["@platforms//os:linux", "@platforms//cpu:aarch64"])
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
            native_runtime(
                name = "native",
                source_archive = "sdk/sdk.txt",
                script = "Source.cs",
            )
            source_sdk(name = "full", sources = "sdk/sdk.txt", bootstrap = "Runner.dll")
            source_sdk(
                name = "split",
                sources = "sdk/sdk.txt",
                bootstrap = "Runner.dll",
                split_fsharp = True,
                stages = ["@rules_msbuild//msbuild/source_sdk:runtime.sh", "@rules_msbuild//msbuild/source_sdk:compiler.sh"],
            )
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

        const string generic = "--extra_execution_platforms=//:generic";
        foreach (var label in new[] { "//:native", "//:full" })
            Contains(Fails("aquery", label, generic, "--lockfile_mode=off"), "While resolving toolchains for target " + label);

        const string managedTest = generic + ",@rules_msbuild//msbuild/source_native:managed_test_platform";
        Contains(Fails("aquery", "//:native", managedTest, "--lockfile_mode=off"), "While resolving toolchains for target //:native");

        const string native = managedTest + ",@rules_msbuild//msbuild/source_native:native_runtime_platform";
        Contains(Fails("aquery", "//:full", native, "--lockfile_mode=off"), "While resolving toolchains for target //:full");

        var raw = BazelStdout("aquery", "mnemonic(\"MSBuild(Graph|GraphRestore|GraphBootstrap|Layout)|RuntimeNative|SourceSdk(Build|Component.*|Assemble)\", set(//:graph //:restore //:tool_layout //:bootstrap //:native //:full //:split))",
            "--output=jsonproto", "--lockfile_mode=off", native + ",@rules_msbuild//msbuild/source_native:source_build_platform");
        var graph = JsonNode.Parse(raw)!;
        var labels = graph["targets"]!.AsArray().ToDictionary(
            row => row!["id"]!.GetValue<int>(),
            row => row!["label"]!.GetValue<string>());
        var worker = new Dictionary<string, string>
        {
            ["block-network"] = "1",
            ["rules-msbuild-worker"] = "source_build_worker",
            ["rules-msbuild-lock"] = Read(Rules + "/msbuild/debian-trixie.sha256").Trim(),
        };
        var expectedInfo = new Dictionary<string, Dictionary<string, string>>
        {
            ["//:full"] = worker,
            ["//:split"] = worker,
            ["//:native"] = new(worker) { ["rules-msbuild-worker"] = "native_runtime_worker" },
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
            if (label is "//:full" or "//:split")
                Contains(action["executionPlatform"]!.ToString(), "//msbuild/source_native:source_build_platform");
            if (label is "//:native" or "//:full" or "//:split")
            {
                var args = action["arguments"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray();
                var index = Array.FindIndex(args, a => a.EndsWith("/msbuild/source_native/build.sh", StringComparison.Ordinal));
                Check(index >= 0 && args[index + 1].EndsWith("/msbuild/debian-trixie.sha256", StringComparison.Ordinal)
                    && args[index + 2] == "/etc/rules-msbuild-toolchain.json" && args[index + 3] == "sdk/sdk.txt",
                    "Unexpected worker inputs: " + string.Join(" ", args));
                if (label == "//:native")
                {
                    Contains(action["executionPlatform"]!.ToString(), "//msbuild/source_native:native_runtime_platform");
                    Check(args[index + 4].EndsWith("/native.generated/runtime.tar", StringComparison.Ordinal)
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
            "SourceSdkComponentFsharp", "SourceSdkAssemble"]), "Unexpected VMR actions: " + string.Join(", ", sdkActions));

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
            ("msbuild_workspace", "tests", "{}"),
        })
        {
            string project = macro switch
            {
                "msbuild_workspace" => "apps = {\"app\": \"App.csproj\"}, ",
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
        foreach (var (args, error) in new[]
        {
            ("project = \"App.csproj\"", "does not accept project"),
            ("library = True", "does not accept library"),
            ("""tests = ["Tests.csproj"]""", "tests must be a dictionary"),
            ("""apps = {"a": "One.csproj"}, libraries = {"b": "One.csproj"}""", "distinct workspace entry projects"),
            ("""apps = {"a": "One.csproj"}, tests = {"a": "Two.csproj"}""", "Conflicting msbuild_workspace target: a"),
            ("""apps = {"a": "One.csproj", "a_publish": "Two.csproj"}""", "Conflicting msbuild_workspace target: a_publish"),
            ("""tests = {"tests": "One.csproj", "b": "Two.csproj"}""", "Conflicting msbuild_workspace target: tests"),
            ("""libraries = {"sync": "One.csproj"}""", "Conflicting msbuild_workspace target: sync"),
            ("""libraries = {"graph_sources": "One.csproj"}""", "Conflicting msbuild_workspace target: graph_sources"),
            ("""apps = {"publish_graph_sources": "One.csproj"}""", "Conflicting msbuild_workspace target: publish_graph_sources"),
            ("""apps = {"graph_partition_restore": "One.csproj"}""", "Conflicting msbuild_workspace target: graph_partition_restore"),
            ("""tests = {"graph__contracts": "One.csproj"}""", "Conflicting msbuild_workspace target: graph__contracts"),
            ("""apps = {"graph__pinned__restore": "One.csproj"}""", "Conflicting msbuild_workspace target: graph__pinned__restore"),
            ("""libraries = {"graph__projects/0": "One.csproj"}""", "Conflicting msbuild_workspace target: graph__projects/0"),
            ("""apps = {"probe": "One.csproj"}""", "Conflicting msbuild_workspace target: probe"),
            ("""tests = {"unit": "Unit.csproj"}, test_options = {"unit": {}}""", "Unknown test project in test_options: unit"),
        })
        {
            Write(Path.Combine(retired, "BUILD.bazel"), $$"""
                load("@rules_msbuild//msbuild:defs.bzl", "msbuild_workspace")
                msbuild_workspace(name = "probe", {{args}})
                """);
            Contains(Fails("query", "@retired//:probe", "--inject_repository=retired=" + retired, "--lockfile_mode=off"), error);
        }
        foreach (var (macro, args, message) in new[]
        {
            ("msbuild_sync", "qualification = None", "selects qualification automatically"),
            ("msbuild_contract", "qualification = None", "selects qualification automatically"),
            ("msbuild_graph", "contract = 'contract.json', runner = None", "selects the graph runner automatically"),
            ("msbuild_graph", "contract = 'contract.json', sandbox_inputs = False", "sandbox_inputs build flag"),
        })
        {
            Write(Path.Combine(retired, "BUILD.bazel"), $$"""
                load("@rules_msbuild//msbuild:defs.bzl", "{{macro}}")
                {{macro}}(name = "probe", {{args}})
                """);
            Contains(Fails("query", "@retired//:probe", "--inject_repository=retired=" + retired, "--lockfile_mode=off"), message);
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
