"""Portable analysis controls for managed launchers and graph helpers."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild:defs.bzl", "MSBuildRuntimeInfo", "msbuild_explain", "msbuild_graph_binary", "msbuild_graph_test")
load("//msbuild/testing:internal.bzl", "sdk_runtime_toolchain")
load(":cross_launchers.bzl", "cross_launcher_tests")
load(":graph_launch_manifests.bzl", "deferred_launcher_tests")
load(":helpers.bzl", "FAKE_SDK_PLATFORM", "VSTEST_RUNNER", "action", "action_names", "assert_inputs", "assert_runfiles", "failure_test", "paths", "platform_config", "request")

def _unused_inputs_uses_managed_helper(env, target):
    build = assert_inputs(env, target, ["tests/analysis/deep__app.graph-request.json"])
    env.expect.that_str(build.argv[0]).contains("dotnet")
    env.expect.that_str(build.argv[2]).equals("graph")
    env.expect.that_collection(build.argv).not_contains("C:/Program Files/Git/bin/bash.exe")

def _layout_uses_managed_artifact_tools(env, target):
    layout = assert_inputs(env, target, ["tests/analysis/dotnet", "tests/analysis/Runner.dll"], mnemonic = "MSBuildLayout")
    env.expect.that_str(layout.argv[0]).contains("dotnet")
    env.expect.that_str(layout.argv[1]).contains("Runner.dll")

def _test_protocol_uses_target_runtime(env, targets):
    host = targets.host[MSBuildRuntimeInfo]
    direct = getattr(host, "runfiles_host", None)
    directory = [host.directory.short_path]
    assert_runfiles(env, targets.test, paths(direct.files) if direct else directory, ["tests/analysis/sdk.txt"] + (directory if direct else []))

def _prepared_graph(env, target):
    build = assert_inputs(env, target, ["tests/analysis/safe_restore.restore"])
    env.expect.that_str(build.argv[0]).contains("dotnet")
    env.expect.that_str(build.argv[1]).contains("Runner.dll")
    env.expect.that_str(build.argv[2]).equals("graph")
    env.expect.that_int(len(build.argv)).equals(4)
    data = request(target, ".graph-request.json")
    env.expect.that_str(data["prepared"]).contains("safe_restore.restore")
    env.expect.that_bool(data["prepare"]).equals(False)
    env.expect.that_collection([item["destination"] for item in data["inputs"]]).contains("tests/analysis/App.csproj")

def _launcher_files(env, target):
    env.expect.that_collection(action_names(target)).not_contains("MSBuildSyncBootstrap")
    assert_runfiles(env, target, ["tests/analysis/Runner.dll"], ["tests/analysis/sdk.txt"])

def _external_windows_executable(env, target):
    install = action(target, "MSBuildWindowsLauncher")
    link = action(target, "Symlink")
    runtime = link.outputs.to_list()[0]
    env.expect.that_bool(link.inputs.to_list()[0].short_path.startswith("../")).equals(False)
    env.expect.that_str(runtime.dirname).equals(target[DefaultInfo].files_to_run.executable.dirname)
    env.expect.that_str(install.argv[5]).equals(runtime.path)
    env.expect.that_collection(target[DefaultInfo].default_runfiles.files.to_list()).contains(runtime)
    env.expect.that_collection(install.inputs.to_list()).not_contains(runtime)

def _windows_executable(env, target):
    default = target[DefaultInfo]
    executable = default.files_to_run.executable
    install = action(target, "MSBuildWindowsLauncher")
    env.expect.that_str(install.argv[2]).equals("windows-launcher")
    env.expect.that_collection(install.outputs.to_list()).contains_exactly([executable])
    env.expect.that_str(executable.basename).equals(target.label.name + ".exe")
    env.expect.that_collection(default.default_runfiles.files.to_list()).contains(executable)
    env.expect.that_collection(action_names(target)).not_contains("MSBuildGraphRuntime")
    launch = request(target, ".launch.json")
    env.expect.that_bool(len(launch.get("runtimeLayout", [])) > 0).equals(True)
    env.expect.that_str(launch["runtimeHost"]["entryFile"]).contains("dotnet.exe")
    env.expect.that_str(launch["runtimeHost"]["directory"]).equals("")

def _unexpected_runtime_impl(_ctx):
    fail("Custom POSIX launchers must not resolve the runtime toolchain")

_unexpected_runtime = rule(implementation = _unexpected_runtime_impl)

def _custom_mtp(env, target):
    env.expect.that_str(request(target, ".launch.json")["runtimeHost"]["launchMode"]).equals("corerun")
    assert_runfiles(env, target, ["tests/analysis/Runner.dll", "tests/analysis/tool_layout.layout", "tests/analysis/payload.txt"], ["tests/analysis/sdk.txt"])

def _custom_windows_mtp(env, target):
    env.expect.that_str(request(target, ".launch.json")["runtimeHost"]["launchMode"]).equals("corerun")
    adapter = action(target, "MSBuildWindowsLauncherRuntime")
    env.expect.that_str(action(target, "MSBuildWindowsLauncher").argv[5]).equals(adapter.outputs.to_list()[0].path)

def native_launcher_tests(name):
    """Defines launcher analysis controls.

    Args:
        name: Prefix for the generated test targets.
    """
    for suffix, os, cpu in [("windows", "windows", "x86_64"), ("unix", "linux", "x86_64"), ("unix_arm64", "linux", "aarch64")]:
        native.platform(name = name + "_" + suffix, constraint_values = ["@platforms//os:" + os, "@platforms//cpu:" + cpu])
    prefix = ":" + name + "_"
    msbuild_graph_binary(name = name + "_split_app", graph = ":selected", project = "App.csproj", tags = ["manual"])
    msbuild_explain(name = name + "_explain", target = "//:graph", tags = ["manual"])
    common = dict(graph = ":graph", project = "App.csproj", tags = ["manual"])
    msbuild_graph_test(name = name + "_mtp_target_runtime", test_protocol = "mtp", **common)
    msbuild_graph_test(name = name + "_locked_runner", test_protocol = "vstest", test_runner = VSTEST_RUNNER, **common)

    win, unix, arm = [prefix + platform for platform in ["windows", "unix", "unix_arm64"]]
    posix = platform_config(arm, arm)
    cross = platform_config(arm, unix)
    windows = platform_config(win, arm, [prefix + "cross_win_x64_runtime_registered"])
    _unexpected_runtime(name = name + "_unused_runtime", tags = ["manual"])
    native.toolchain(name = name + "_unused", toolchain = prefix + "unused_runtime", toolchain_type = "//msbuild:runtime_toolchain_type", tags = ["manual"])
    custom = platform_config(arm, arm, [prefix + "unused"])
    msbuild_graph_test(name = name + "_custom_mtp", test_protocol = "mtp", runtime_host = ":source_host", adapter_host = ":smoke_host", **common)
    msbuild_graph_test(name = name + "_custom_vstest", test_protocol = "vstest", runtime_host = ":smoke_host", test_runner = VSTEST_RUNNER, **common)
    msbuild_graph_binary(name = name + "_custom_windows", graph = ":selected", project = "App.csproj", runtime_host = prefix + "cross_win_x64_runtime", tags = ["manual"])
    msbuild_graph_test(name = name + "_custom_windows_mtp", test_protocol = "mtp", runtime_host = ":source_host", adapter_host = prefix + "cross_win_x64_host", **common)
    mtp = prefix + "mtp_target_runtime"
    explain = prefix + "explain"
    tests = []
    sdk_runtime_toolchain(name = name + "_corerun", runtime = ":source_host", tags = ["manual"])
    native.toolchain(name = name + "_corerun_registered", toolchain = prefix + "corerun", toolchain_type = "//msbuild:runtime_toolchain_type", tags = ["manual"])
    corerun = platform_config(arm, arm, [prefix + "corerun_registered"])
    for suffix, target, message in [
        ("mtp", mtp, "MTP with corerun requires an explicit dotnet adapter_host"),
        ("vstest", prefix + "locked_runner", "VSTest requires a dotnet runtime host"),
        ("explain", explain, "msbuild_explain requires a dotnet runtime toolchain"),
    ]:
        test = name + "_corerun_" + suffix + "_test"
        failure_test(test, target, message, corerun)
        tests.append(test)
    for reserved in ["DotNet", "sub/ARTIFACTTOOLS"]:
        msbuild_graph_binary(name = reserved, graph = ":selected", project = "App.csproj", tags = ["manual"])
        test = name + "_reserved_" + reserved.rsplit("/", 1)[-1].lower() + "_test"
        failure_test(test, ":" + reserved, "Windows launcher basename is reserved", windows)
        tests.append(test)
    for suffix, target, config, check in [
        ("layout_managed_tools", ":tool_layout", FAKE_SDK_PLATFORM, _layout_uses_managed_artifact_tools),
        ("unused_inputs_managed", ":deep__app", platform_config(win, arm), _unused_inputs_uses_managed_helper),
        ("mtp_posix", mtp, posix, _launcher_files),
        ("custom_vstest", prefix + "custom_vstest", custom, _launcher_files),
        ("custom_mtp", prefix + "custom_mtp", custom, _custom_mtp),
        ("custom_windows", prefix + "custom_windows", windows, _windows_executable),
        ("custom_windows_mtp", prefix + "custom_windows_mtp", platform_config(win, arm, [prefix + "unused"]), _custom_windows_mtp),
        ("mtp_posix_cross", mtp, cross, _launcher_files),
        ("windows_external", "@workspace_proj//:explain", windows, _external_windows_executable),
        ("windows_executable", prefix + "split_app", windows, _windows_executable),
        ("prepared_graph", ":prepared", FAKE_SDK_PLATFORM, _prepared_graph),
        ("explain_cross", explain, cross, _launcher_files),
        ("explain", explain, FAKE_SDK_PLATFORM, _launcher_files),
    ]:
        test = name + "_" + suffix + "_test"
        analysis_test(name = test, target = target, config_settings = config, impl = check)
        tests.append(test)
    analysis_test(name = name + "_mtp_target_runtime_test", targets = {"test": mtp, "host": ":fake_runtime"}, config_settings = FAKE_SDK_PLATFORM, impl = _test_protocol_uses_target_runtime)
    tests.append(name + "_mtp_target_runtime_test")
    for suffix, target, message in [
        ("locked_runner", prefix + "locked_runner", "Managed MTP/VSTest adapter requires a runtime"),
        ("managed_adapter", mtp, "Managed MTP/VSTest adapter requires a runtime"),
        ("explicit_adapter", prefix + "custom_mtp", "Managed MTP/VSTest adapter requires a runtime"),
        ("sync", "//:init", "ProjectSync launcher requires an SDK"),
        ("diagnostic", explain, "Managed msbuild_explain requires an SDK"),
    ]:
        test = name + "_" + suffix + "_mismatch_test"
        failure_test(test, target, message + " matching the target OS and CPU", platform_config(unix, arm))
        tests.append(test)
    deferred_launcher_tests(name = name + "_deferred", windows = windows, posix = posix, cross = cross)
    native.test_suite(name = name, tests = tests + [name + "_deferred"] + cross_launcher_tests(name))
