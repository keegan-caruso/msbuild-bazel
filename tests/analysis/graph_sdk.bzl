"""SDK bootstrap, runtime and native tool selection."""

load("@platforms_contrib//os/linux/libc/glibc:glibc.bzl", "glibc_version_constraints")
load("@platforms_contrib//os/linux/libc/musl:musl.bzl", "musl_version_constraints")
load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild:defs.bzl", "MSBuildRuntimeInfo", "msbuild_layout")
load("//msbuild:graph.bzl", "msbuild_graph_runner")
load("//msbuild:sync.bzl", "msbuild_sync_runner")
load("//msbuild:toolchain.bzl", "msbuild_toolchain")
load("//msbuild/testing:internal.bzl", "sdk_components_for_target", "sdk_components_target", "sdk_files", "sdk_runner", "sdk_runtime", "shell_launcher_attrs", "target_native_tools")
load(":helpers.bzl", "action", "assert_env", "assert_inputs", "expose_output_groups", "failure_cases", "failure_test", "paths", "platform_config", "synthetic_sdk")

_NativeToolsProbeInfo = provider("Whether native helper tools resolved in this configuration.", fields = ["enabled", "launcher"])

def _native_tools_probe_impl(ctx):
    return [_NativeToolsProbeInfo(
        enabled = ctx.toolchains[Label("//msbuild:native_tools_type")] != None,
        launcher = target_native_tools(ctx) != None,
    )]

_native_tools_probe = rule(
    implementation = _native_tools_probe_impl,
    attrs = shell_launcher_attrs(),
    toolchains = [
        config_common.toolchain_type(Label("//msbuild:native_tools_type"), mandatory = False),
        config_common.toolchain_type(Label("//msbuild:target_native_tools_type"), mandatory = False),
    ],
)

def _exec_probe_wrapper_impl(ctx):
    return [ctx.attr.dep[_NativeToolsProbeInfo]]

_exec_probe_wrapper = rule(
    implementation = _exec_probe_wrapper_impl,
    attrs = {"dep": attr.label(providers = [_NativeToolsProbeInfo], cfg = "exec", mandatory = True)},
)

def _classified_sdk(env, targets):
    files = targets.raw[DefaultInfo].files
    env.expect.that_collection(paths(targets.classified[DefaultInfo].files)).contains_exactly(paths(files))
    dotnet = targets.raw[DefaultInfo].files_to_run.executable
    direct = sdk_components_for_target(dotnet, targets.raw, "11.0.101")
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
    bootstrap = action(target, "MSBuildRunnerBootstrap")
    _deterministic_bootstrap(env, bootstrap)
    env.expect.that_collection(paths(bootstrap.outputs)).contains("tests/analysis/generated_sdk_runner/ArtifactTools.dll")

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

def _native_helpers_in_exec(env, target, expected):
    env.expect.that_bool(target[_NativeToolsProbeInfo].enabled).equals(expected)

def _helper_abi(env, targets, execution, launcher):
    tools = targets.probe[_NativeToolsProbeInfo]
    env.expect.that_bool(tools.enabled).equals(execution)
    env.expect.that_bool(tools.launcher).equals(launcher)
    layout = action(targets.layout, "MSBuildLayout")
    env.expect.that_str(layout.argv[0]).contains("ArtifactTools" if execution else "dotnet")
    if not execution:
        env.expect.that_str(layout.argv[1]).contains("Runner.dll")

def _helper_abi_tests(name):
    # Pin the execution platform so Bazel cannot prefer the local host when
    # a worker lacks the optional native toolchain.
    native.constraint_setting(name = "helper_worker")
    native.constraint_value(name = "helper_fixture", constraint_setting = ":helper_worker")
    _native_tools_probe(name = "native_abi_probe", exec_compatible_with = [":helper_fixture"], tags = ["manual"])
    msbuild_layout(name = "native_abi_layout", paths = {"sdk.txt": "sdk.txt"}, exec_compatible_with = [":helper_fixture"], tags = ["manual"])
    for cpu in ["aarch64", "x86_64"]:
        prefix = name + "_native_" + cpu + "_"
        for suffix, abi in [
            ("glibc", glibc_version_constraints("2.34")),
            ("old", glibc_version_constraints("2.33")),
            ("musl", musl_version_constraints("1.2")),
            ("unspecified", []),
        ]:
            native.platform(
                name = prefix + suffix,
                constraint_values = ["@platforms//os:linux", "@platforms//cpu:" + cpu, ":helper_fixture"] + abi,
            )
        for worker, target in [("glibc", "glibc"), ("glibc", "old"), ("old", "glibc"), ("musl", "musl"), ("unspecified", "unspecified")]:
            analysis_test(
                name = prefix + worker + "_to_" + target,
                targets = {"probe": ":native_abi_probe", "layout": ":native_abi_layout"},
                config_settings = platform_config(":" + prefix + target, ":" + prefix + worker, native_helpers = True),
                impl = lambda env, subject, run = worker, launch = target: _helper_abi(env, subject, run == "glibc", launch == "glibc"),
            )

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
    sdk_components_target(name = "generated_sdk_components", sdk = ":generated_sdk", **common)
    for kind, sdk in [("generated", ":generated_sdk"), ("classified", ":generated_sdk_components")]:
        sdk_runner(name = kind + "_sdk_runner", sdk = sdk, project = "App.csproj", sources = ":sdk_files", **common)
    analysis_test(
        name = name + "_classified_sdk_membership",
        targets = {"raw": ":generated_sdk", "classified": ":generated_sdk_components"},
        impl = _classified_sdk,
    )
    analysis_test(
        name = name + "_classified_sdk_runner",
        target = ":classified_sdk_runner",
        impl = lambda env, target: env.expect.that_collection(paths(action(target, "MSBuildRunnerBootstrap").inputs)).contains_at_least(["tests/analysis/generated_sdk/dotnet", "tests/analysis/generated_sdk/sdk/11.0.101/mock.targets", "tests/analysis/sdk.txt"]),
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
    for target, source, attrs in [
        ("generated_sdk_declared", ":generated_sdk", {"declared_subsets": True, "host_runtime": [":generated_sdk_host_runtime"]}),
        ("generated_sdk_declared_forwarded", ":generated_sdk_declared", {}),
    ]:
        sdk_files(name = target, srcs = [source], dotnet = ":generated_sdk_dotnet", tags = ["manual"], **attrs)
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
    sdk_runtime(name = "generated_sdk_invalid_runtime", files = ":generated_sdk_off_root", runtime_only = True, **runtime)
    failure_test(name + "_runtime_excluded_root_guard", ":generated_sdk_invalid_runtime", "SDK artifacts must be rooted beside dotnet:")
    _helper_abi_tests(name)
    _exec_probe_wrapper(name = "exec_native_tools_probe", dep = ":native_abi_probe", exec_compatible_with = [":helper_fixture"], tags = ["manual"])
    for mode, enabled in [("enabled", True), ("disabled", False)]:
        analysis_test(
            name = name + "_native_helpers_" + mode + "_in_exec",
            target = ":exec_native_tools_probe",
            config_settings = platform_config(execution = ":" + name + "_native_aarch64_glibc", native_helpers = enabled),
            impl = lambda env, target, value = enabled: _native_helpers_in_exec(env, target, value),
        )
    msbuild_toolchain(name = "adapter_sdk", dotnet = "dotnet", runner = "Runner.dll", sdk = ":sdk_files", reuse_sdk_assemblies = True, tags = ["manual"])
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
