"""Portable analysis controls for the native Bash launcher contract."""

load("@rules_shell//shell/toolchains:sh_toolchain.bzl", "sh_toolchain")
load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("@rules_testing//lib:truth.bzl", "matching")
load("@rules_testing//lib:util.bzl", "TestingAspectInfo")
load("//msbuild:defs.bzl", "MSBuildRuntimeInfo", "msbuild_graph_binary", "msbuild_graph_test")
load("//msbuild:native_tools.bzl", "msbuild_native_tools")
load("//msbuild:sync.bzl", "msbuild_explain")
load("//msbuild/testing:defs.bzl", "SHELL_LAUNCHER_TOOLCHAINS", "SHELL_TOOLCHAIN", "shell_launcher", "shell_launcher_attrs")
load("//msbuild/testing:launchers.bzl", "launcher_fixtures")
load(":cross_launchers.bzl", "cross_launcher_tests")
load(":graph_launch_manifests.bzl", "deferred_launcher_tests")
load(":helpers.bzl", "FAKE_SDK_PLATFORM", "action", "paths", "request")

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
    generated = action(target, "MSBuildShellLauncher")
    env.expect.that_str(generated.argv[0]).contains("_synthetic_launcher_maker.sh")
    env.expect.that_collection(paths(generated.inputs)).not_contains("tests/analysis/dotnet")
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
    env.expect.that_collection([item.mnemonic for item in target[TestingAspectInfo].actions]).not_contains("MSBuildShellLauncher")

def _unused_inputs_uses_managed_helper(env, target):
    build = action(target, "MSBuildGraph")
    env.expect.that_str(build.argv[0]).contains("dotnet")
    env.expect.that_str(build.argv[2]).equals("graph")
    env.expect.that_collection(build.argv).not_contains("C:/Program Files/Git/bin/bash.exe")
    env.expect.that_collection(paths(build.inputs)).contains("tests/analysis/deep__app.graph-request.json")

def _layout_uses_native_artifact_tools(env, target):
    layout = action(target, "MSBuildLayout")
    env.expect.that_str(layout.argv[0]).contains("ArtifactTools")
    env.expect.that_collection(paths(layout.inputs)).not_contains("tests/analysis/dotnet")

def _test_protocol_uses_target_runtime(env, targets):
    runfiles = paths(targets.test[DefaultInfo].default_runfiles.files)
    host = targets.host[MSBuildRuntimeInfo]
    direct = getattr(host, "runfiles_host", None)
    if direct:
        env.expect.that_collection(runfiles).contains_at_least(paths(direct.files))
        env.expect.that_collection(runfiles).not_contains(host.directory.short_path)
    else:
        env.expect.that_collection(runfiles).contains(host.directory.short_path)
    env.expect.that_collection(runfiles).not_contains("tests/analysis/sdk.txt")

def _unified_native_prepared_graph(env, target):
    build = action(target, "MSBuildGraph")
    env.expect.that_str(build.argv[0]).contains("dotnet")
    env.expect.that_str(build.argv[1]).equals("graph")
    env.expect.that_int(len(build.argv)).equals(3)
    data = request(target, ".graph-request.json")
    env.expect.that_str(data["prepared"]).contains("safe_restore.restore")
    env.expect.that_bool(data["prepare"]).equals(False)
    env.expect.that_collection([item["destination"] for item in data["inputs"]]).contains("tests/analysis/App.csproj")
    env.expect.that_collection(paths(build.inputs)).contains("tests/analysis/safe_restore.restore")

def _diagnostic_unified_native(env, target):
    env.expect.that_collection([a.mnemonic for a in target[TestingAspectInfo].actions]).not_contains("MSBuildSyncBootstrap")
    runfiles = paths(target[DefaultInfo].default_runfiles.files)
    env.expect.that_collection(runfiles).contains("tests/analysis/dotnet")
    env.expect.that_collection(runfiles).not_contains("tests/analysis/sdk.txt")
    env.expect.that_collection(runfiles).not_contains("tests/analysis/Runner.dll")

def _diagnostic_managed_no_sdk(env, target):
    env.expect.that_collection([a.mnemonic for a in target[TestingAspectInfo].actions]).not_contains("MSBuildSyncBootstrap")
    runfiles = paths(target[DefaultInfo].default_runfiles.files)
    env.expect.that_collection(runfiles).contains("tests/analysis/Runner.dll")
    env.expect.that_collection(runfiles).not_contains("tests/analysis/sdk.txt")

def _mtp_posix_unified_native(env, target):
    runfiles = paths(target[DefaultInfo].default_runfiles.files)
    env.expect.that_collection(runfiles).contains("tests/analysis/dotnet")
    env.expect.that_collection(runfiles).not_contains("tests/analysis/Runner.dll")

def _mtp_posix_cross_managed_fallback(env, target):
    runfiles = paths(target[DefaultInfo].default_runfiles.files)
    env.expect.that_collection(runfiles).contains("tests/analysis/Runner.dll")

def _windows_pe(env, target):
    default = target[DefaultInfo]
    executable = default.files_to_run.executable
    install = action(target, "MSBuildNativeLauncher")
    env.expect.that_str(install.argv[1]).equals("install")
    env.expect.that_collection(install.outputs.to_list()).contains_exactly([executable])
    env.expect.that_str(executable.basename).equals(target.label.name + ".exe")
    env.expect.that_collection(default.default_runfiles.files.to_list()).contains(executable)
    return install

def _windows_unified_executable(env, target):
    _windows_pe(env, target)
    mnemonics = [a.mnemonic for a in target[TestingAspectInfo].actions]
    env.expect.that_collection(mnemonics).contains("MSBuildNativeLauncher")
    env.expect.that_collection(mnemonics).not_contains("MSBuildGraphRuntime")
    launch = request(target, ".launch.json")
    env.expect.that_bool(len(launch.get("runtimeLayout", [])) > 0).equals(True)
    env.expect.that_str(launch["runtimeHost"]["entryFile"]).contains("dotnet")
    env.expect.that_str(launch["runtimeHost"]["directory"]).equals("")

def _windows_legacy_executable(env, target):
    install = _windows_pe(env, target)
    env.expect.that_str(install.argv[0]).contains("launcher-template.txt")
    env.expect.that_str(install.argv[2]).contains("tests/analysis/dotnet")
    mnemonics = [a.mnemonic for a in target[TestingAspectInfo].actions]
    env.expect.that_collection(mnemonics).contains("MSBuildNativeLauncher")
    env.expect.that_collection(mnemonics).contains("MSBuildGraphRuntime")
    launch = request(target, ".launch.json")
    env.expect.that_bool("runtimeLayout" in launch).equals(False)
    env.expect.that_bool("entryFile" in launch["runtimeHost"]).equals(False)
    directories = [file.short_path for file in target[DefaultInfo].default_runfiles.files.to_list() if file.is_directory]
    env.expect.that_collection([path[3:] if path.startswith("../") else "_main/" + path for path in directories]).contains(launch["runtimeHost"]["directory"])

def native_launcher_tests(name):
    """Defines native launcher analysis controls.

    Args:
        name: Prefix for the generated test targets.
    """
    native.platform(name = name + "_windows", constraint_values = ["@platforms//os:windows", "@platforms//cpu:x86_64"])
    native.platform(name = name + "_unix", constraint_values = ["@platforms//os:linux", "@platforms//cpu:x86_64"])
    native.platform(name = name + "_unix_arm64", constraint_values = ["@platforms//os:linux", "@platforms//cpu:aarch64"])
    synthetic_launcher_maker(name = name + "_synthetic_launcher_maker", tags = ["manual"])
    native.toolchain(
        name = name + "_maker_toolchain",
        toolchain = ":" + name + "_synthetic_launcher_maker",
        toolchain_type = _LAUNCHER_MAKER_TOOLCHAIN,
        target_compatible_with = ["@platforms//os:windows"],
    )
    maker_toolchains = [str(Label(":" + name + "_maker_toolchain"))]
    sh_toolchain(name = name + "_shell", path = "C:/Program Files/Git/bin/bash.exe", launcher = ":launcher-template.txt", tags = ["manual"])
    native.toolchain(name = name + "_toolchain", toolchain = ":" + name + "_shell", toolchain_type = SHELL_TOOLCHAIN)
    sh_toolchain(name = name + "_missing_shell", path = "C:/bash.exe", tags = ["manual"])
    native.toolchain(name = name + "_missing_toolchain", toolchain = ":" + name + "_missing_shell", toolchain_type = SHELL_TOOLCHAIN)
    probe(name = name + "_generated", tags = ["manual"])

    # An inert external file exercises repository-relative lookup; no launcher executes.
    probe(name = name + "_external", script = "@platforms//:LICENSE", tags = ["manual"])
    settings = {"//command_line_option:platforms": str(Label(":" + name + "_windows")), "//command_line_option:extra_toolchains": maker_toolchains + [str(Label(":" + name + "_toolchain"))], "//command_line_option:enable_runfiles": "no"}
    launcher_fixtures(name = name + "_fixtures", testonly = True, tags = ["manual"])
    analysis_test(name = name + "_fixtures_test", target = ":" + name + "_fixtures", config_settings = settings, impl = _fixture_launchers)
    for suffix in ["generated", "external"]:
        analysis_test(name = name + "_" + suffix + "_test", target = ":" + name + "_" + suffix, config_settings = settings, impl = _windows)

    # The launcher policy stays manifest-first even when a symlink tree exists.
    symlinks = dict(settings)
    symlinks["//command_line_option:enable_runfiles"] = "yes"
    analysis_test(name = name + "_symlinks_test", target = ":" + name + "_generated", config_settings = symlinks, impl = _windows)
    analysis_test(name = name + "_unix_test", target = ":" + name + "_generated", config_settings = {"//command_line_option:platforms": str(Label(":" + name + "_unix"))}, impl = _unix)
    missing = dict(settings)
    missing["//command_line_option:extra_toolchains"] = maker_toolchains + [str(Label(":" + name + "_missing_toolchain"))]
    analysis_test(name = name + "_missing_test", target = ":" + name + "_generated", config_settings = missing, expect_failure = True, impl = lambda env, subject: env.expect.that_target(subject).failures().contains_predicate(matching.contains("require a shell toolchain")))
    msbuild_graph_test(name = name + "_mtp_target_runtime", graph = ":graph", project = "App.csproj", test_protocol = "mtp", tags = ["manual"])
    analysis_test(
        name = name + "_mtp_target_runtime_test",
        targets = {"test": ":" + name + "_mtp_target_runtime", "host": ":fake_runtime"},
        config_settings = FAKE_SDK_PLATFORM,
        impl = _test_protocol_uses_target_runtime,
    )
    analysis_test(
        name = name + "_layout_native_tools_test",
        target = ":tool_layout",
        config_settings = {str(Label("//msbuild:native_helpers")): True},
        impl = _layout_uses_native_artifact_tools,
    )
    analysis_test(
        name = name + "_unused_inputs_managed_test",
        target = ":deep__app",
        config_settings = {
            "//command_line_option:platforms": str(Label(":" + name + "_windows")),
            "//command_line_option:extra_execution_platforms": [str(Label(":" + name + "_unix_arm64"))],
            "//command_line_option:extra_toolchains": [str(Label(":" + name + "_toolchain"))],
            str(Label("//msbuild:native_helpers")): False,
        },
        impl = _unused_inputs_uses_managed_helper,
    )
    msbuild_native_tools(
        name = name + "_unified_osx",
        runtime_identifier = "osx-arm64",
        artifact_tools = ":dotnet",
    )
    msbuild_native_tools(
        name = name + "_unified_linux_arm64",
        runtime_identifier = "linux-arm64",
        artifact_tools = ":dotnet",
    )
    msbuild_native_tools(
        name = name + "_unified_linux_x64",
        runtime_identifier = "linux-x64",
        artifact_tools = ":dotnet",
    )
    msbuild_native_tools(
        name = name + "_unified_win_x64",
        runtime_identifier = "win-x64",
        artifact_tools = ":dotnet",
    )
    msbuild_native_tools(
        name = name + "_legacy_win_x64",
        runtime_identifier = "win-x64",
        artifact_tools = ":dotnet",
        build_launcher = ":launcher-template.txt",
        unified = False,
    )
    unified_toolchains = [
        str(Label(":" + name + "_unified_osx")),
        str(Label(":" + name + "_unified_linux_arm64")),
        str(Label(":" + name + "_unified_linux_x64")),
    ]
    msbuild_graph_binary(name = name + "_split_app", graph = ":selected", project = "App.csproj", tags = ["manual"])
    analysis_test(
        name = name + "_mtp_posix_unified_native_test",
        target = ":" + name + "_mtp_target_runtime",
        config_settings = {
            "//command_line_option:platforms": str(Label(":" + name + "_unix")),
            "//command_line_option:extra_execution_platforms": [str(Label(":" + name + "_unix"))],
            "//command_line_option:extra_toolchains": [str(Label(":" + name + "_unified_linux_x64"))],
            str(Label("//msbuild:native_helpers")): False,
        },
        impl = _mtp_posix_unified_native,
    )
    cross_settings = {
        "//command_line_option:platforms": str(Label(":" + name + "_unix_arm64")),
        "//command_line_option:extra_execution_platforms": [str(Label(":" + name + "_unix"))],
        "//command_line_option:extra_toolchains": [str(Label(":" + name + "_unified_linux_x64"))],
        str(Label("//msbuild:native_helpers")): False,
    }
    analysis_test(
        name = name + "_mtp_posix_cross_managed_test",
        target = ":" + name + "_mtp_target_runtime",
        config_settings = cross_settings,
        impl = _mtp_posix_cross_managed_fallback,
    )
    analysis_test(
        name = name + "_windows_unified_executable_test",
        target = ":" + name + "_split_app",
        config_settings = {
            "//command_line_option:platforms": str(Label(":" + name + "_windows")),
            "//command_line_option:extra_execution_platforms": [str(Label(":" + name + "_windows"))],
            "//command_line_option:extra_toolchains": maker_toolchains + [str(Label(":" + name + "_unified_win_x64")), str(Label(":" + name + "_toolchain"))],
            str(Label("//msbuild:native_helpers")): False,
        },
        impl = _windows_unified_executable,
    )
    analysis_test(
        name = name + "_windows_legacy_executable_test",
        target = ":" + name + "_split_app",
        config_settings = {
            "//command_line_option:platforms": str(Label(":" + name + "_windows")),
            "//command_line_option:extra_execution_platforms": [str(Label(":" + name + "_windows"))],
            "//command_line_option:extra_toolchains": maker_toolchains + [str(Label(":" + name + "_legacy_win_x64")), str(Label(":" + name + "_toolchain"))],
            str(Label("//msbuild:native_helpers")): False,
        },
        impl = _windows_legacy_executable,
    )
    msbuild_explain(name = name + "_explain", target = "//:graph", tags = ["manual"])
    analysis_test(
        name = name + "_unified_prepared_graph_test",
        target = ":prepared",
        config_settings = {
            "//command_line_option:extra_toolchains": unified_toolchains,
            str(Label("//msbuild:native_helpers")): False,
        },
        impl = _unified_native_prepared_graph,
    )
    analysis_test(
        name = name + "_explain_unified_native_test",
        target = ":" + name + "_explain",
        config_settings = {
            "//command_line_option:extra_toolchains": unified_toolchains,
            str(Label("//msbuild:native_helpers")): False,
        },
        impl = _diagnostic_unified_native,
    )
    analysis_test(
        name = name + "_explain_cross_managed_test",
        target = ":" + name + "_explain",
        config_settings = cross_settings,
        impl = _diagnostic_managed_no_sdk,
    )
    analysis_test(
        name = name + "_explain_managed_test",
        target = ":" + name + "_explain",
        config_settings = FAKE_SDK_PLATFORM | {str(Label("//msbuild:native_helpers")): False},
        impl = _diagnostic_managed_no_sdk,
    )
    msbuild_graph_test(name = name + "_sdk_runner", graph = ":graph", project = "App.csproj", test_protocol = "vstest", test_sdk_runner = True, tags = ["manual"])
    for suffix, target, purpose in [
        ("sdk_runner", ":" + name + "_sdk_runner", "test_sdk_runner"),
        ("managed_adapter", ":" + name + "_mtp_target_runtime", "Managed MTP/VSTest adapter"),
        ("sync", "//:init", "ProjectSync launcher"),
        ("diagnostic", ":" + name + "_explain", "Managed msbuild_explain"),
    ]:
        analysis_test(
            name = name + "_" + suffix + "_mismatch_test",
            target = target,
            config_settings = {
                "//command_line_option:platforms": str(Label(":" + name + "_unix")),
                "//command_line_option:extra_execution_platforms": [str(Label(":" + name + "_unix_arm64"))],
                str(Label("//msbuild:native_helpers")): False,
            },
            expect_failure = True,
            impl = lambda env, subject, purpose = purpose: env.expect.that_target(subject).failures().contains_predicate(matching.contains(purpose + " requires an SDK matching the target OS and CPU")),
        )
    deferred_launcher_tests(
        name = name + "_deferred",
        windows = {
            "//command_line_option:platforms": str(Label(":" + name + "_windows")),
            "//command_line_option:extra_execution_platforms": [str(Label(":" + name + "_windows"))],
            "//command_line_option:extra_toolchains": maker_toolchains + [str(Label(":" + name + "_unified_win_x64")), str(Label(":" + name + "_toolchain"))],
            str(Label("//msbuild:native_helpers")): False,
        },
        posix = {
            "//command_line_option:platforms": str(Label(":" + name + "_unix")),
            "//command_line_option:extra_execution_platforms": [str(Label(":" + name + "_unix"))],
            "//command_line_option:extra_toolchains": [str(Label(":" + name + "_unified_linux_x64"))],
            str(Label("//msbuild:native_helpers")): False,
        },
        cross = cross_settings,
    )
    native.test_suite(name = name, tests = [name + "_" + suffix + "_test" for suffix in [
        "generated",
        "external",
        "symlinks",
        "unix",
        "missing",
        "mtp_target_runtime",
        "layout_native_tools",
        "unused_inputs_managed",
        "unified_prepared_graph",
        "explain_unified_native",
        "explain_cross_managed",
        "explain_managed",
        "sdk_runner_mismatch",
        "managed_adapter_mismatch",
        "sync_mismatch",
        "diagnostic_mismatch",
        "mtp_posix_unified_native",
        "mtp_posix_cross_managed",
        "windows_unified_executable",
        "windows_legacy_executable",
    ]] + [name + "_deferred"] + cross_launcher_tests(name))
