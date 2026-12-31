"""Portable analysis controls for the native Bash launcher contract."""

load("@rules_shell//shell/toolchains:sh_toolchain.bzl", "sh_toolchain")
load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild:defs.bzl", "MSBuildRuntimeInfo", "msbuild_explain", "msbuild_graph_binary", "msbuild_graph_test", "msbuild_native_tools")
load("//msbuild/testing:internal.bzl", "SHELL_LAUNCHER_TOOLCHAINS", "SHELL_TOOLCHAIN", "shell_launcher", "shell_launcher_attrs")
load("//msbuild/testing:launchers.bzl", "launcher_fixtures")
load(":cross_launchers.bzl", "cross_launcher_tests")
load(":graph_launch_manifests.bzl", "deferred_launcher_tests")
load(":helpers.bzl", "FAKE_SDK_PLATFORM", "UNIFIED_TOOLS", "action", "action_names", "assert_inputs", "assert_runfiles", "failure_test", "paths", "platform_config", "request")

ScriptInfo = provider("The original script wrapped by the launcher probe.", fields = ["file"])

_LAUNCHER_MAKER_TOOLCHAIN = Label("@bazel_tools//tools/launcher:launcher_maker_toolchain_type")

def _synthetic_launcher_maker(ctx):
    binary = ctx.actions.declare_file(ctx.label.name + ".sh")
    ctx.actions.write(binary, "#!/usr/bin/env bash\nexit 1\n", is_executable = True)
    return [platform_common.ToolchainInfo(binary = binary)]

# Analysis-only Windows platforms must not build Bazel's C++ launcher maker.
synthetic_launcher_maker = rule(implementation = _synthetic_launcher_maker)

def _probe(ctx):
    script = ctx.file.script
    if not script:
        script = ctx.actions.declare_file(ctx.label.name + " script.sh")
        ctx.actions.write(script, "#!/usr/bin/env bash\nexit 0\n", is_executable = True)
    executable = shell_launcher(ctx, script)
    return [DefaultInfo(executable = executable, runfiles = ctx.runfiles(files = [script, executable])), ScriptInfo(file = script)]

probe = rule(
    implementation = _probe,
    attrs = dict(shell_launcher_attrs(), script = attr.label(allow_single_file = True)),
    executable = True,
    toolchains = SHELL_LAUNCHER_TOOLCHAINS,
)

def _windows(env, target):
    generated = assert_inputs(env, target, exclude = ["tests/analysis/dotnet"], mnemonic = "MSBuildShellLauncher")
    env.expect.that_str(generated.argv[0]).contains("_synthetic_launcher_maker.sh")
    script = target[ScriptInfo].file
    executable = target[DefaultInfo].files_to_run.executable
    env.expect.that_str(executable.extension).equals("exe")
    env.expect.that_collection(generated.argv).contains_at_least([
        "binary_type=Bash",
        "workspace_name=_main",
        "symlink_runfiles_enabled=0",
        "bash_bin_path=C:/Program Files/Git/bin/bash.exe",
        "bash_file_rlocationpath=" + (script.short_path[3:] if script.short_path.startswith("../") else "_main/" + script.short_path),
    ])
    env.expect.that_collection(target[DefaultInfo].default_runfiles.files.to_list()).contains_at_least([script, executable])
    env.expect.that_collection([file.basename for file in generated.inputs.to_list()]).contains("launcher-template.txt")

def _fixture_launchers(env, target):
    files = [f.basename for f in target[DefaultInfo].files.to_list()]
    for mode in ["binary", "writable", "corerun", "conflict"]:
        script = "launch_" + mode
        env.expect.that_collection(files).contains_at_least([script, script + ".exe"])

def _unix(env, target):
    env.expect.that_str(target[DefaultInfo].files_to_run.executable.path).equals(target[ScriptInfo].file.path)
    env.expect.that_collection(action_names(target)).not_contains("MSBuildShellLauncher")

def _unused_inputs_uses_managed_helper(env, target):
    build = assert_inputs(env, target, ["tests/analysis/deep__app.graph-request.json"])
    env.expect.that_str(build.argv[0]).contains("dotnet")
    env.expect.that_str(build.argv[2]).equals("graph")
    env.expect.that_collection(build.argv).not_contains("C:/Program Files/Git/bin/bash.exe")

def _layout_uses_native_artifact_tools(env, target):
    layout = assert_inputs(env, target, exclude = ["tests/analysis/dotnet"], mnemonic = "MSBuildLayout")
    env.expect.that_str(layout.argv[0]).contains("ArtifactTools")

def _test_protocol_uses_target_runtime(env, targets):
    host = targets.host[MSBuildRuntimeInfo]
    direct = getattr(host, "runfiles_host", None)
    directory = [host.directory.short_path]
    assert_runfiles(env, targets.test, paths(direct.files) if direct else directory, ["tests/analysis/sdk.txt"] + (directory if direct else []))

def _unified_native_prepared_graph(env, target):
    build = assert_inputs(env, target, ["tests/analysis/safe_restore.restore"])
    env.expect.that_str(build.argv[0]).contains("dotnet")
    env.expect.that_str(build.argv[1]).equals("graph")
    env.expect.that_int(len(build.argv)).equals(3)
    data = request(target, ".graph-request.json")
    env.expect.that_str(data["prepared"]).contains("safe_restore.restore")
    env.expect.that_bool(data["prepare"]).equals(False)
    env.expect.that_collection([item["destination"] for item in data["inputs"]]).contains("tests/analysis/App.csproj")

def _launcher_files(native, diagnostic = False):
    def check(env, target):
        required = ["tests/analysis/dotnet" if native else "tests/analysis/Runner.dll"]
        excluded = ["tests/analysis/Runner.dll"] if native else []
        if diagnostic:
            env.expect.that_collection(action_names(target)).not_contains("MSBuildSyncBootstrap")
            excluded.append("tests/analysis/sdk.txt")
        assert_runfiles(env, target, required, excluded)

    return check

def _windows_executable(env, target, unified):
    default = target[DefaultInfo]
    executable = default.files_to_run.executable
    install = action(target, "MSBuildNativeLauncher")
    env.expect.that_str(install.argv[1]).equals("install")
    env.expect.that_collection(install.outputs.to_list()).contains_exactly([executable])
    env.expect.that_str(executable.basename).equals(target.label.name + ".exe")
    env.expect.that_collection(default.default_runfiles.files.to_list()).contains(executable)
    mnemonics = env.expect.that_collection(action_names(target))
    mnemonics.contains("MSBuildNativeLauncher")
    launch = request(target, ".launch.json")
    if unified:
        mnemonics.not_contains("MSBuildGraphRuntime")
        env.expect.that_bool(len(launch.get("runtimeLayout", [])) > 0).equals(True)
        env.expect.that_str(launch["runtimeHost"]["entryFile"]).contains("dotnet")
        env.expect.that_str(launch["runtimeHost"]["directory"]).equals("")
        return
    mnemonics.contains("MSBuildGraphRuntime")
    env.expect.that_str(install.argv[0]).contains("launcher-template.txt")
    env.expect.that_str(install.argv[2]).contains("tests/analysis/dotnet")
    env.expect.that_bool("runtimeLayout" in launch).equals(False)
    env.expect.that_bool("entryFile" in launch["runtimeHost"]).equals(False)
    directories = [file.short_path for file in target[DefaultInfo].default_runfiles.files.to_list() if file.is_directory]
    env.expect.that_collection([path[3:] if path.startswith("../") else "_main/" + path for path in directories]).contains(launch["runtimeHost"]["directory"])

def native_launcher_tests(name):
    """Defines native launcher analysis controls.

    Args:
        name: Prefix for the generated test targets.
    """
    for suffix, os, cpu in [("windows", "windows", "x86_64"), ("unix", "linux", "x86_64"), ("unix_arm64", "linux", "aarch64")]:
        native.platform(name = name + "_" + suffix, constraint_values = ["@platforms//os:" + os, "@platforms//cpu:" + cpu])
    synthetic_launcher_maker(name = name + "_synthetic_launcher_maker", tags = ["manual"])
    native.toolchain(
        name = name + "_maker_toolchain",
        toolchain = ":" + name + "_synthetic_launcher_maker",
        toolchain_type = _LAUNCHER_MAKER_TOOLCHAIN,
        target_compatible_with = ["@platforms//os:windows"],
    )
    prefix = ":" + name + "_"
    maker = prefix + "maker_toolchain"
    shell = prefix + "toolchain"
    for suffix, path, launcher in [("", "C:/Program Files/Git/bin/bash.exe", ":launcher-template.txt"), ("missing_", "C:/bash.exe", None)]:
        sh_toolchain(name = name + "_" + suffix + "shell", path = path, launcher = launcher, tags = ["manual"])
        native.toolchain(name = name + "_" + suffix + "toolchain", toolchain = prefix + suffix + "shell", toolchain_type = SHELL_TOOLCHAIN)
    probe(name = name + "_generated", tags = ["manual"])

    # An inert external file exercises repository-relative lookup; no launcher executes.
    probe(name = name + "_external", script = "@platforms//:LICENSE", tags = ["manual"])
    launcher_fixtures(name = name + "_fixtures", testonly = True, tags = ["manual"])
    for suffix, rid in [("osx", "osx-arm64"), ("linux_arm64", "linux-arm64"), ("linux_x64", "linux-x64"), ("win_x64", "win-x64")]:
        msbuild_native_tools(name = name + "_unified_" + suffix, runtime_identifier = rid, artifact_tools = ":dotnet")
    msbuild_native_tools(name = name + "_legacy_win_x64", runtime_identifier = "win-x64", artifact_tools = ":dotnet", build_launcher = ":launcher-template.txt", unified = False)
    msbuild_graph_binary(name = name + "_split_app", graph = ":selected", project = "App.csproj", tags = ["manual"])
    msbuild_explain(name = name + "_explain", target = "//:graph", tags = ["manual"])
    for case, protocol in [("mtp_target_runtime", "mtp"), ("sdk_runner", "vstest")]:
        msbuild_graph_test(name = name + "_" + case, graph = ":graph", project = "App.csproj", test_protocol = protocol, tags = ["manual"])

    win, unix, arm = [prefix + platform for platform in ["windows", "unix", "unix_arm64"]]
    settings = platform_config(win, toolchains = [maker, shell]) | {"//command_line_option:enable_runfiles": "no"}
    symlinks = settings | {"//command_line_option:enable_runfiles": "yes"}
    missing = settings | platform_config(toolchains = [maker, prefix + "missing_toolchain"])
    unified = platform_config(toolchains = UNIFIED_TOOLS, native_helpers = False)
    posix = platform_config(unix, unix, [prefix + "unified_linux_x64"], False)
    cross = posix | platform_config(arm)
    windows = platform_config(win, win, [maker, prefix + "unified_win_x64", shell], False)
    legacy = platform_config(win, win, [maker, prefix + "legacy_win_x64", shell], False)
    mtp = prefix + "mtp_target_runtime"
    explain = prefix + "explain"
    generated = prefix + "generated"
    tests = []
    for suffix, target, config, check in [
        ("fixtures", prefix + "fixtures", settings, _fixture_launchers),
        ("generated", generated, settings, _windows),
        ("external", prefix + "external", settings, _windows),
        ("symlinks", generated, symlinks, _windows),
        ("unix", generated, platform_config(unix), _unix),
        ("layout_native_tools", ":tool_layout", platform_config(execution = "//containers:linux_amd64", native_helpers = True), _layout_uses_native_artifact_tools),
        ("unused_inputs_managed", ":deep__app", platform_config(win, arm, [shell], False), _unused_inputs_uses_managed_helper),
        ("mtp_posix_unified_native", mtp, posix, _launcher_files(True)),
        ("mtp_posix_cross_managed", mtp, cross, _launcher_files(False)),
        ("windows_unified_executable", prefix + "split_app", windows, lambda env, target: _windows_executable(env, target, True)),
        ("windows_legacy_executable", prefix + "split_app", legacy, lambda env, target: _windows_executable(env, target, False)),
        ("unified_prepared_graph", ":prepared", unified, _unified_native_prepared_graph),
        ("explain_unified_native", explain, unified, _launcher_files(True, diagnostic = True)),
        ("explain_cross_managed", explain, cross, _launcher_files(False, diagnostic = True)),
        ("explain_managed", explain, FAKE_SDK_PLATFORM | platform_config(native_helpers = False), _launcher_files(False, diagnostic = True)),
    ]:
        test = name + "_" + suffix + "_test"
        analysis_test(name = test, target = target, config_settings = config, impl = check)
        tests.append(test)
    analysis_test(name = name + "_mtp_target_runtime_test", targets = {"test": mtp, "host": ":fake_runtime"}, config_settings = FAKE_SDK_PLATFORM, impl = _test_protocol_uses_target_runtime)
    tests.append(name + "_mtp_target_runtime_test")
    failure_test(name + "_missing_test", generated, "require a shell toolchain", missing)
    tests.append(name + "_missing_test")
    for suffix, target, purpose in [
        ("sdk_runner", prefix + "sdk_runner", "VSTest SDK runner"),
        ("managed_adapter", mtp, "Managed MTP/VSTest adapter"),
        ("sync", "//:init", "ProjectSync launcher"),
        ("diagnostic", explain, "Managed msbuild_explain"),
    ]:
        test = name + "_" + suffix + "_mismatch_test"
        failure_test(test, target, purpose + " requires an SDK matching the target OS and CPU", platform_config(unix, arm, native_helpers = False))
        tests.append(test)
    deferred_launcher_tests(name = name + "_deferred", windows = windows, posix = posix, cross = cross)
    native.test_suite(name = name, tests = tests + [name + "_deferred"] + cross_launcher_tests(name))
