"""SDK bootstrap, runtime and native tool selection."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild:defs.bzl", "MSBuildRuntimeInfo", "msbuild_graph_runner")
load("//msbuild:sync.bzl", "msbuild_sync_runner")
load("//msbuild:toolchain.bzl", "msbuild_toolchain")
load("//msbuild/source_sdk:source_action.bzl", "native_driver")
load("//msbuild/testing:defs.bzl", "sdk_components_for_target", "sdk_components_target", "sdk_files", "sdk_runner", "sdk_runtime")
load(":helpers.bzl", "action", "failure_test", "paths", "request")

_NativeToolsProbeInfo = provider("Whether native helper tools resolved in this configuration.", fields = ["enabled"])

def _native_tools_probe_impl(ctx):
    return [_NativeToolsProbeInfo(enabled = ctx.toolchains[Label("//msbuild:native_tools_type")] != None)]

_native_tools_probe = rule(
    implementation = _native_tools_probe_impl,
    toolchains = [config_common.toolchain_type(Label("//msbuild:native_tools_type"), mandatory = False)],
)

def _exec_probe_wrapper_impl(ctx):
    return [ctx.attr.dep[_NativeToolsProbeInfo]]

_exec_probe_wrapper = rule(
    implementation = _exec_probe_wrapper_impl,
    attrs = {"dep": attr.label(providers = [_NativeToolsProbeInfo], cfg = "exec", mandatory = True)},
)

def _generated_sdk_impl(ctx):
    root = ctx.label.name + "/"
    dotnet = ctx.actions.declare_file(root + "dotnet")
    ctx.actions.write(dotnet, "#!/bin/sh\n", is_executable = True)
    files = [dotnet]
    host_runtime = [dotnet]
    for relative in ["host/fxr/mock", "shared/Microsoft.NETCore.App/mock", "sdk/11.0.101/mock.targets", "LICENSE.txt"]:
        file = ctx.actions.declare_file(root + relative)
        ctx.actions.write(file, "")
        files.append(file)
        if relative.startswith("host/") or relative.startswith("shared/"):
            host_runtime.append(file)
    return [
        DefaultInfo(files = depset(files), executable = dotnet),
        OutputGroupInfo(dotnet = depset([dotnet]), host_runtime = depset(host_runtime)),
    ]

_generated_sdk = rule(implementation = _generated_sdk_impl, executable = True)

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

def _deterministic_bootstrap(env, target, bootstrap):
    for key, value in {"TZ": "UTC", "LANG": "C.UTF-8", "Deterministic": "true"}.items():
        env.expect.that_str(bootstrap.env.get(key)).equals(value)
    args = bootstrap.argv
    if args[1] == "bootstrap":
        if len(args) == 3:
            env.expect.that_bool(request(target, ".bootstrap.json")["pathMap"]).equals(True)
        else:
            env.expect.that_str(args[-3]).equals("1")
    else:
        command = " ".join(args)
        env.expect.that_str(command).contains("-p:MapSources=true")
        env.expect.that_str(command).contains("-p:Deterministic=true")

def _sdk_runner_exec_alignment(env, target):
    bootstrap = action(target, "MSBuildRunnerBootstrap")
    _deterministic_bootstrap(env, target, bootstrap)
    env.expect.that_collection(paths(bootstrap.outputs)).contains("tests/analysis/generated_sdk_runner/ArtifactTools.dll")

def _sdk_host_runfiles_host(env, target):
    host = target[MSBuildRuntimeInfo]
    direct = getattr(host, "runfiles_host", None)
    env.expect.that_bool(direct != None).equals(True)
    env.expect.that_str(direct.dotnet.short_path).equals("tests/analysis/dotnet")
    env.expect.that_collection(paths(direct.files)).contains("tests/analysis/sdk.txt")

def _bootstrap_inputs(env, targets, mnemonic):
    expected = paths(targets.sources[DefaultInfo].files) + paths(targets.sdk[DefaultInfo].files)
    bootstrap = action(targets.runner, mnemonic)
    _deterministic_bootstrap(env, targets.runner, bootstrap)
    env.expect.that_collection(paths(bootstrap.inputs)).contains_at_least(expected)

def _graph_bootstrap_inputs(env, targets):
    _bootstrap_inputs(env, targets, "MSBuildGraphBootstrap")

def _sync_bootstrap_inputs(env, targets):
    _bootstrap_inputs(env, targets, "MSBuildSyncBootstrap")

def _runtime_membership(env, target, runtime_only):
    root = "tests/analysis/generated_sdk/"
    expected = [root + path for path in ["dotnet", "host/fxr/mock", "shared/Microsoft.NETCore.App/mock"]]
    sdk_file = root + "sdk/11.0.101/mock.targets"
    license_file = root + "LICENSE.txt"
    if not runtime_only:
        expected.extend([sdk_file, license_file])
    env.expect.that_collection(paths(target[MSBuildRuntimeInfo].runfiles_host.files)).contains_exactly(expected)
    inputs = paths(action(target, "DotnetSdkRuntime").inputs)
    env.expect.that_collection(inputs).contains_at_least(expected)
    if runtime_only:
        env.expect.that_collection(inputs).not_contains(sdk_file)
        env.expect.that_collection(inputs).not_contains(license_file)

def _runtime_filtered(env, target):
    _runtime_membership(env, target, True)

def _runtime_unfiltered(env, target):
    _runtime_membership(env, target, False)

def _native_helpers_in_exec(env, target, expected):
    env.expect.that_bool(target[_NativeToolsProbeInfo].enabled).equals(expected)

def _adapter_flags(env, target):
    args = action(target, "MSBuildGraphBootstrap").argv
    if args[1] == "bootstrap":
        if len(args) == 3:
            env.expect.that_bool(request(target, ".bootstrap.json")["reuse"]).equals(True)
        else:
            env.expect.that_str(args[-2]).equals("1")
        return
    command = " ".join(args)
    env.expect.that_str(command).contains("-p:RulesMSBuildCopyEngine=false")
    env.expect.that_str(command).contains("-p:UseAppHost=false")

def _adapter_defaults(env, target):
    args = action(target, "MSBuildGraphBootstrap").argv
    if args[1] == "bootstrap":
        if len(args) == 3:
            env.expect.that_bool(request(target, ".bootstrap.json")["reuse"]).equals(False)
        else:
            env.expect.that_str(args[-2]).equals("0")
        return
    command = " ".join(args)
    env.expect.that_bool("RulesMSBuildCopyEngine" in command).equals(False)

def sdk_tests(name):
    """Register SDK checks with the supplied test name prefix.

    Args:
        name: Test name prefix.
    """

    _generated_sdk(name = "generated_sdk", tags = ["manual"])
    native.filegroup(name = "generated_sdk_dotnet", srcs = [":generated_sdk"], output_group = "dotnet", tags = ["manual"])
    sdk_components_target(
        name = "generated_sdk_components",
        dotnet = ":generated_sdk_dotnet",
        sdk = ":generated_sdk",
        sdk_version = "11.0.101",
        tags = ["manual"],
    )
    analysis_test(
        name = name + "_classified_sdk_membership",
        targets = {"raw": ":generated_sdk", "classified": ":generated_sdk_components"},
        impl = _classified_sdk,
    )
    sdk_runner(
        name = "classified_sdk_runner",
        dotnet = ":generated_sdk_dotnet",
        sdk = ":generated_sdk_components",
        sdk_version = "11.0.101",
        project = "App.csproj",
        sources = ":sdk_files",
        tags = ["manual"],
    )
    analysis_test(
        name = name + "_classified_sdk_runner",
        target = ":classified_sdk_runner",
        impl = lambda env, target: env.expect.that_collection(paths(action(target, "MSBuildRunnerBootstrap").inputs)).contains_at_least(["tests/analysis/generated_sdk/dotnet", "tests/analysis/generated_sdk/sdk/11.0.101/mock.targets", "tests/analysis/sdk.txt"]),
    )
    for mismatch in ["version", "dotnet"]:
        msbuild_toolchain(
            name = "classified_sdk_bad_" + mismatch,
            dotnet = "dotnet" if mismatch == "dotnet" else ":generated_sdk_dotnet",
            sdk = ":generated_sdk_components",
            sdk_version = "11.0.100" if mismatch == "version" else "11.0.101",
            runner = "Runner.dll",
            tags = ["manual"],
        )
        failure_test(name + "_classified_sdk_bad_" + mismatch, ":classified_sdk_bad_" + mismatch, "SDK classification must match the declared dotnet and SDK version")
    sdk_runner(
        name = "generated_sdk_runner",
        dotnet = ":generated_sdk_dotnet",
        sdk = ":generated_sdk",
        sdk_version = "11.0.101",
        project = "App.csproj",
        sources = ":sdk_files",
        tags = ["manual"],
    )
    analysis_test(
        name = name + "_sdk_runner_exec_alignment",
        target = ":generated_sdk_runner",
        config_settings = {"//command_line_option:compilation_mode": "opt"},
        impl = _sdk_runner_exec_alignment,
    )
    sdk_runtime(
        name = "fake_sdk_host",
        dotnet = "dotnet",
        files = ":sdk_files",
        runtime_identifier = "linux-arm64",
        runtime_only = False,
        sdk_version = "11.0.101",
        tags = ["manual"],
        version = "11.0.0",
    )
    analysis_test(
        name = name + "_sdk_host_runfiles_host",
        target = ":fake_sdk_host",
        impl = _sdk_host_runfiles_host,
    )
    native.filegroup(name = "generated_sdk_host_runtime", srcs = [":generated_sdk"], output_group = "host_runtime", tags = ["manual"])
    sdk_files(
        name = "generated_sdk_declared",
        srcs = [":generated_sdk"],
        dotnet = ":generated_sdk_dotnet",
        declared_subsets = True,
        host_runtime = [":generated_sdk_host_runtime"],
        tags = ["manual"],
    )
    sdk_files(
        name = "generated_sdk_declared_forwarded",
        srcs = [":generated_sdk_declared"],
        dotnet = ":generated_sdk_dotnet",
        tags = ["manual"],
    )
    for runtime_only in [False, True]:
        suffix = "filtered" if runtime_only else "unfiltered"
        sdk_runtime(
            name = "generated_sdk_" + suffix,
            dotnet = ":generated_sdk_dotnet",
            files = ":generated_sdk",
            runtime_identifier = "linux-arm64",
            runtime_only = runtime_only,
            tags = ["manual"],
            version = "11.0.1",
        )
        analysis_test(
            name = name + "_runtime_" + suffix,
            target = ":generated_sdk_" + suffix,
            impl = _runtime_filtered if runtime_only else _runtime_unfiltered,
        )
        sdk_runtime(
            name = "generated_sdk_declared_" + suffix,
            dotnet = ":generated_sdk_dotnet",
            files = ":generated_sdk_declared_forwarded",
            runtime_identifier = "linux-arm64",
            runtime_only = runtime_only,
            tags = ["manual"],
            version = "11.0.1",
        )
        analysis_test(
            name = name + "_runtime_declared_" + suffix,
            target = ":generated_sdk_declared_" + suffix,
            impl = _runtime_filtered if runtime_only else _runtime_unfiltered,
        )
    native.filegroup(name = "generated_sdk_off_root", srcs = [":generated_sdk", "sdk.txt"], tags = ["manual"])
    sdk_runtime(
        name = "generated_sdk_invalid_runtime",
        dotnet = ":generated_sdk_dotnet",
        files = ":generated_sdk_off_root",
        runtime_identifier = "linux-arm64",
        runtime_only = True,
        tags = ["manual"],
        version = "11.0.1",
    )
    failure_test(name + "_runtime_excluded_root_guard", ":generated_sdk_invalid_runtime", "SDK artifacts must be rooted beside dotnet:")
    _native_tools_probe(name = "native_tools_probe", tags = ["manual"])
    _exec_probe_wrapper(name = "exec_native_tools_probe", dep = ":native_tools_probe", tags = ["manual"])
    analysis_test(
        name = name + "_native_helpers_enabled_in_exec",
        target = ":exec_native_tools_probe",
        config_settings = {str(Label("//msbuild:native_helpers")): True},
        impl = lambda env, target: _native_helpers_in_exec(env, target, True),
    )
    analysis_test(
        name = name + "_native_helpers_disabled_in_exec",
        target = ":exec_native_tools_probe",
        config_settings = {str(Label("//msbuild:native_helpers")): False},
        impl = lambda env, target: _native_helpers_in_exec(env, target, False),
    )
    msbuild_toolchain(name = "adapter_sdk", dotnet = "dotnet", runner = "Runner.dll", sdk = ":sdk_files", reuse_sdk_assemblies = True, tags = ["manual"])
    native.toolchain(name = "adapter_toolchain", toolchain = ":adapter_sdk", toolchain_type = "//msbuild:toolchain_type", tags = ["manual"])
    native_driver(name = "driver_bootstrap", driver_project = "App.csproj", driver_source = "Source.cs", driver_sdk = ":fake_sdk", tags = ["manual"])
    analysis_test(
        name = name + "_driver_bootstrap",
        target = ":driver_bootstrap",
        impl = lambda env, target: _deterministic_bootstrap(env, target, action(target, "SourceSdkDriver")),
    )
    msbuild_graph_runner(name = "adapter_runner", tags = ["manual"])
    msbuild_sync_runner(name = "sdk_sync_runner", tags = ["manual"])
    analysis_test(
        name = name + "_graph_bootstrap_inputs",
        targets = {"runner": ":adapter_runner", "sources": "//tools/GraphBuild:sources", "sdk": ":sdk_files"},
        impl = _graph_bootstrap_inputs,
    )
    analysis_test(
        name = name + "_sync_bootstrap_inputs",
        targets = {"runner": ":sdk_sync_runner", "sources": "//tools/ProjectSync:sources", "sdk": ":sdk_files"},
        impl = _sync_bootstrap_inputs,
    )
    analysis_test(name = name + "_adapter_defaults", target = ":adapter_runner", impl = _adapter_defaults)
    analysis_test(name = name + "_adapter_reuse", target = ":adapter_runner", config_settings = {"//command_line_option:extra_toolchains": [str(Label(":adapter_toolchain"))]}, impl = _adapter_flags)
