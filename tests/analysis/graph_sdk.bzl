"""SDK bootstrap, and runtime selection."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild:defs.bzl", "MSBuildRuntimeInfo")
load("//msbuild:graph.bzl", "msbuild_graph_runner")
load("//msbuild:sync.bzl", "msbuild_sync_runner")
load("//msbuild:toolchain.bzl", "msbuild_toolchain")
load("//msbuild/testing:internal.bzl", "sdk_components", "sdk_components_for_target", "sdk_components_target", "sdk_declared_layout", "sdk_file_layout", "sdk_files", "sdk_runner", "sdk_runtime")
load(":helpers.bzl", "action", "assert_env", "assert_inputs", "expose_output_groups", "failure_cases", "failure_test", "paths", "platform_config", "synthetic_sdk")

def _classified_sdk(env, targets):
    files = targets.raw[DefaultInfo].files
    env.expect.that_collection(paths(targets.classified[DefaultInfo].files)).contains_exactly(paths(files))
    dotnet = targets.raw[DefaultInfo].files_to_run.executable
    direct = sdk_components(dotnet, files.to_list(), "11.0.101")
    shared = sdk_components_for_target(dotnet, targets.classified, "11.0.101")
    env.expect.that_dict(shared.identity).contains_exactly(direct.identity)
    for field in ["runtime", "managed", "restore"]:
        env.expect.that_collection(paths(getattr(shared, field))).contains_exactly(paths(getattr(direct, field)))
    for field in ["host", "runtime", "targets", "compiler", "nuget", "packs", "optional", "other"]:
        env.expect.that_collection(paths(getattr(shared.parts, field))).contains_exactly(paths(getattr(direct.parts, field)))

def _deterministic_bootstrap(env, bootstrap):
    assert_env(env, bootstrap, {"TZ": "UTC", "LANG": "C.UTF-8", "Deterministic": "true"})
    args = bootstrap.argv
    env.expect.that_str(args[1]).equals("exec")
    env.expect.that_bool(args[2].endswith("/MSBuild.dll")).equals(True)
    env.expect.that_collection(args).contains_at_least(["-p:MapSources=true", "-p:Deterministic=true", "-p:UseSharedCompilation=false"])

def _sdk_runner_exec_alignment(env, target):
    bootstrap = action(target, "CustomBootstrap")
    _deterministic_bootstrap(env, bootstrap)
    root = "tests/analysis/generated_sdk_runner/"
    env.expect.that_collection(paths(bootstrap.outputs)).contains_exactly([root + "Custom.dll", root + "Custom.deps.json"])
    env.expect.that_collection(paths(target[OutputGroupInfo].runner)).contains_exactly([root + "Custom.dll"])
    env.expect.that_collection(paths(bootstrap.inputs)).contains("tests/analysis/App.csproj")

def _sdk_host_runfiles_host(env, target):
    host = target[MSBuildRuntimeInfo]
    direct = getattr(host, "runfiles_host", None)
    env.expect.that_bool(direct != None).equals(True)
    env.expect.that_str(direct.dotnet.short_path).equals("tests/analysis/dotnet")
    env.expect.that_collection(paths(direct.files)).contains("tests/analysis/sdk.txt")

def _bootstrap_inputs(env, targets, mnemonic):
    expected = paths(targets.sources[DefaultInfo].files) + paths(targets.sdk[DefaultInfo].files)
    _deterministic_bootstrap(env, assert_inputs(env, targets.runner, expected, mnemonic = mnemonic))

def _runtime_membership(env, target, runtime_only):
    root = "tests/analysis/generated_sdk/"
    expected = [root + path for path in ["dotnet", "host/fxr/mock", "shared/Microsoft.NETCore.App/mock"]]
    extra = [root + "sdk/11.0.101/mock.targets", root + "LICENSE.txt"]
    if not runtime_only:
        expected.extend(extra)
    env.expect.that_collection(paths(target[MSBuildRuntimeInfo].runfiles_host.files)).contains_exactly(expected)
    assert_inputs(env, target, expected, extra if runtime_only else [], "DotnetSdkRuntime")

def _adapter_flags(env, target, reuse):
    command = " ".join(action(target, "MSBuildGraphBootstrap").argv)
    if reuse:
        env.expect.that_str(command).contains("-p:RulesMSBuildCopyEngine=false")
        env.expect.that_str(command).contains("-p:UseAppHost=false")
    else:
        env.expect.that_bool("RulesMSBuildCopyEngine" in command).equals(False)

def sdk_tests(name):
    """Register SDK checks with the supplied test name prefix.

    Args:
        name: Test name prefix.
    """

    synthetic_sdk(name = "generated_sdk", tags = ["manual"])
    expose_output_groups("generated_sdk", ["dotnet", "host_runtime"])
    common = dict(dotnet = ":generated_sdk_dotnet", sdk_version = "11.0.101", tags = ["manual"])
    sdk_components_target(name = "generated_sdk_components", sdk = ":generated_sdk", sdk_version = common["sdk_version"], tags = ["manual"])
    payload = dict(common, project = "App.csproj", sources = ":sdk_files", outputs = ["Custom.dll", "Custom.deps.json"], mnemonic = "CustomBootstrap")
    sdk_runner(name = "generated_sdk_runner", sdk = ":generated_sdk_components", **payload)
    sdk_runner(name = "unclassified_sdk_runner", sdk = ":generated_sdk", **payload)
    failure_test(name + "_runner_requires_components", ":unclassified_sdk_runner", "_SdkComponentsInfo")
    msbuild_toolchain(name = "unclassified_toolchain", sdk = ":generated_sdk", runner = "Runner.dll", **common)
    failure_test(name + "_toolchain_requires_components", ":unclassified_toolchain", "_SdkComponentsInfo")
    analysis_test(
        name = name + "_classified_sdk_membership",
        targets = {"raw": ":generated_sdk", "classified": ":generated_sdk_components"},
        impl = _classified_sdk,
    )
    analysis_test(
        name = name + "_classified_sdk_runner",
        target = ":generated_sdk_runner",
        impl = lambda env, target: env.expect.that_collection(paths(action(target, "CustomBootstrap").inputs)).contains_at_least(["tests/analysis/generated_sdk/dotnet", "tests/analysis/generated_sdk/sdk/11.0.101/mock.targets", "tests/analysis/sdk.txt"]),
    )
    failure_cases(name + "_classified_sdk_bad", msbuild_toolchain, dict(common, sdk = ":generated_sdk_components", runner = "Runner.dll"), [
        (case, overrides, "SDK classification must match the declared dotnet and SDK version")
        for case, overrides in [("version", {"sdk_version": "11.0.100"}), ("dotnet", {"dotnet": "dotnet"})]
    ], prefix = "classified_sdk_bad_")
    analysis_test(
        name = name + "_sdk_runner_exec_alignment",
        target = ":generated_sdk_runner",
        config_settings = {"//command_line_option:compilation_mode": "opt"},
        impl = _sdk_runner_exec_alignment,
    )
    sdk_runtime(name = "fake_sdk_host", dotnet = "dotnet", files = ":sdk_files", runtime_identifier = "linux-arm64", runtime_only = False, sdk_version = "11.0.101", tags = ["manual"], version = "11.0.0")
    analysis_test(name = name + "_sdk_host_runfiles_host", target = ":fake_sdk_host", impl = _sdk_host_runfiles_host)
    sdk_declared_layout(name = "generated_sdk_declared", srcs = [":generated_sdk"], dotnet = ":generated_sdk_dotnet", host_runtime = [":generated_sdk_host_runtime"], tags = ["manual"])
    sdk_files(name = "generated_sdk_declared_forwarded", srcs = [":generated_sdk_declared"], dotnet = ":generated_sdk_dotnet", tags = ["manual"])
    runtime = dict(dotnet = ":generated_sdk_dotnet", runtime_identifier = "linux-arm64", tags = ["manual"], version = "11.0.1")
    for kind, files in [("", ":generated_sdk"), ("declared_", ":generated_sdk_declared_forwarded")]:
        for runtime_only in [False, True]:
            suffix = kind + ("filtered" if runtime_only else "unfiltered")
            sdk_runtime(name = "generated_sdk_" + suffix, files = files, runtime_only = runtime_only, **runtime)
            analysis_test(
                name = name + "_runtime_" + suffix,
                target = ":generated_sdk_" + suffix,
                impl = lambda env, target, filtered = runtime_only: _runtime_membership(env, target, filtered),
            )
    native.filegroup(name = "generated_sdk_off_root", srcs = [":generated_sdk", "sdk.txt"], tags = ["manual"])
    sdk_runtime(name = "untyped_runtime", files = ":generated_sdk_host_runtime", runtime_only = True, **runtime)
    failure_test(name + "_runtime_requires_layout", ":untyped_runtime", "MSBuildSdkLayoutInfo")
    sdk_components_target(name = "untyped_components", sdk = ":generated_sdk_host_runtime", sdk_version = common["sdk_version"], tags = ["manual"])
    failure_test(name + "_components_require_layout", ":untyped_components", "MSBuildSdkLayoutInfo")
    sdk_runtime(name = "mismatched_runtime", files = ":sdk_files", **runtime)
    failure_test(name + "_runtime_wrong_host", ":mismatched_runtime", "SDK subsets must use the same dotnet executable")
    sdk_file_layout(name = "generated_sdk_invalid_runtime", srcs = [":generated_sdk_off_root"], dotnet = ":generated_sdk_dotnet", tags = ["manual"])
    failure_test(name + "_runtime_excluded_root_guard", ":generated_sdk_invalid_runtime", "SDK artifacts must be rooted beside dotnet:")
    msbuild_toolchain(name = "adapter_sdk", dotnet = "dotnet", runner = "Runner.dll", sdk = ":sdk_files_components", reuse_sdk_assemblies = True, tags = ["manual"])
    native.toolchain(name = "adapter_toolchain", toolchain = ":adapter_sdk", toolchain_type = "//msbuild:toolchain_type", tags = ["manual"])
    msbuild_graph_runner(name = "adapter_runner", tags = ["manual"])
    msbuild_sync_runner(name = "sdk_sync_runner", tags = ["manual"])
    for kind, runner, tool, mnemonic in [
        ("graph", ":adapter_runner", "GraphBuild", "MSBuildGraphBootstrap"),
        ("sync", ":sdk_sync_runner", "ProjectSync", "MSBuildSyncBootstrap"),
    ]:
        analysis_test(
            name = name + "_" + kind + "_bootstrap_inputs",
            targets = {"runner": runner, "sources": "//tools/" + tool + ":sources", "sdk": ":sdk_files"},
            impl = lambda env, targets, step = mnemonic: _bootstrap_inputs(env, targets, step),
        )
    for mode, settings in [("defaults", {}), ("reuse", platform_config(toolchains = [":adapter_toolchain"]))]:
        analysis_test(
            name = name + "_adapter_" + mode,
            target = ":adapter_runner",
            config_settings = settings,
            impl = lambda env, target, reuse = (mode == "reuse"): _adapter_flags(env, target, reuse),
        )
