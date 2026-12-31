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
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph", "msbuild_graph_restore", "msbuild_graph_runner", "msbuild_layout", "msbuild_native_toolchain_packages")
            load("@rules_msbuild//msbuild:toolchain.bzl", "msbuild_toolchain")
            load("@rules_msbuild//msbuild/source_native:native_action.bzl", "native_runtime")
            load("@rules_msbuild//msbuild/private:sdk_bootstrap.bzl", "sdk_runtime")
            load("@rules_msbuild//msbuild/source_sdk:source_action.bzl", "native_driver", "source_sdk")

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
            msbuild_native_toolchain_packages(name = "packages", packages = {}, archive = True)
            native_runtime(
                name = "native",
                driver = ":tool_layout",
                source_archive = "sdk/sdk.txt",
                script = "Source.cs",
            )
            sdk_runtime(
                name = "controller",
                dotnet = "sdk/dotnet",
                files = ":sdk_files",
                runtime_identifier = "linux-arm64",
                version = "11.0.1",
                sdk_version = "11.0.101",
            )
            native_driver(name = "driver", driver_sdk = ":controller", driver_project = "App.csproj", driver_source = "Source.cs")
            source_sdk(name = "full", driver = ":driver", sources = "sdk/sdk.txt", bootstrap = "Runner.dll")
            source_sdk(
                name = "split",
                driver = ":driver",
                sources = "sdk/sdk.txt",
                bootstrap = "Runner.dll",
                split_fsharp = True,
                stages = ["@rules_msbuild//msbuild/source_sdk:runtime.sh", "@rules_msbuild//msbuild/source_sdk:compiler.sh"],
            )
            msbuild_graph_restore(
                name = "restore",
                runner = ":runner_payload",
                contract = "contract.json",
                srcs = ["App.csproj"],
            )
            msbuild_graph(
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

        const string native = generic + ",@rules_msbuild//msbuild/source_native:native_runtime_platform";
        Contains(Fails("aquery", "//:full", native, "--lockfile_mode=off"), "While resolving toolchains for target //:full");

        var raw = BazelStdout("aquery", "mnemonic(\"MSBuild(Graph|GraphRestore|GraphBootstrap|Layout|NativeToolchainPackages|NativeToolchainArchive)|RuntimeNative|SourceSdk(Build|Component.*|Assemble)\", set(//:packages //:graph //:restore //:tool_layout //:bootstrap //:native //:full //:split))",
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
            ["//:packages"] = new() { ["block-network"] = "1" },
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
            if (label == "//:native")
            {
                Contains(action["executionPlatform"]!.ToString(), "//msbuild/source_native:native_runtime_platform");
                var args = action["arguments"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray();
                Check(args[2] == "--worker" && args[3].EndsWith("/msbuild/debian-trixie.sha256", StringComparison.Ordinal)
                    && args[4] == "sdk/sdk.txt" && args[5] == "Source.cs" && args[6].EndsWith("/native.generated/runtime.tar", StringComparison.Ordinal),
                    "Unexpected worker inputs: " + string.Join(" ", args));
            }
            if (label is "//:full" or "//:split")
            {
                var args = action["arguments"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray();
                Check(args[2] == "--worker" && args[3].EndsWith("/msbuild/debian-trixie.sha256", StringComparison.Ordinal)
                    && args[4] == "sdk/sdk.txt" && args[5] == "build-native.sh" && args[^1] == "--sdk-product",
                    "Unexpected SDK worker inputs: " + string.Join(" ", args));
                sdkActions.Add(action["mnemonic"]!.GetValue<string>());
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
            load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")
            msbuild_sync(name = "contract", projects = ["App.csproj"], contract_only = True)
            """);
        Contains(Fails("query", "@retired//:contract", "--inject_repository=retired=" + retired, "--lockfile_mode=off"),
            "contract_only requires a complete srcs workspace snapshot");
        foreach (var (file, macro, option, defaultValue) in new[]
        {
            ("graph", "msbuild_graph", "cache_restore", "False"),
            ("sync", "msbuild_sync", "contract_only", "True"),
            ("defs", "msbuild_app", "tests", "[]"),
        })
        {
            string project = macro == "msbuild_app" ? "project = \"App.csproj\", " : "";
            Write(Path.Combine(retired, "BUILD.bazel"), $$"""
                load("@rules_msbuild//msbuild:{{file}}.bzl", "{{macro}}")
                {{macro}}(name = "probe", {{project}}{{option}} = select({"//conditions:default": {{defaultValue}},}))
                """);
            Contains(Fails("query", "@retired//:probe", "--inject_repository=retired=" + retired, "--lockfile_mode=off"),
                option + " must be known during macro expansion and cannot use select()");
        }
        foreach (var option in new[] { "qualification_cache", "seed_build_cache" })
        {
            foreach (var flag in new[] { "True", "False" })
            {
                Write(Path.Combine(retired, "BUILD.bazel"),
                    "load(\"@rules_msbuild//msbuild:sync.bzl\", \"msbuild_sync\")\n" +
                    $"msbuild_sync(name = \"sync\", projects = [\"App.csproj\"], {option} = {flag})\n");
                Contains(Fails("query", "@retired//:sync", "--inject_repository=retired=" + retired, "--lockfile_mode=off"),
                    "caches were retired");
            }
        }
    }
}
