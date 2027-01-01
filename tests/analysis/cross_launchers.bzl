"""Runfile and action contracts for Linux workers building foreign launchers."""

load("@rules_shell//shell/toolchains:sh_toolchain.bzl", "sh_toolchain")
load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild:defs.bzl", "msbuild_native_tools", "msbuild_sdk")
load("//msbuild/testing:internal.bzl", "SHELL_TOOLCHAIN", "sdk_apphost")
load(":helpers.bzl", "action", "failure_test", "platform_config", "request", "runfile_paths")

def _target_files_impl(ctx):
    for file in ctx.outputs.outs:
        ctx.actions.write(file, "analysis fixture", is_executable = file.basename.startswith("dotnet"))

_target_files = rule(
    implementation = _target_files_impl,
    attrs = {"outs": attr.output_list(mandatory = True)},
)

def _apphost(env, targets, rid):
    build = action(targets.graph)
    inputs = [f for f in build.inputs.to_list() if f.short_path.startswith("tests/analysis/target-sdk/")]
    env.expect.that_collection([f.short_path for f in inputs]).contains_exactly(["tests/analysis/target-sdk/apphost"])
    env.expect.that_dict(json.decode(build.env["RULES_MSBUILD_GRAPH_APPHOST"])).contains_exactly({"Rid": rid, "Source": inputs[0].path})
    restore = action(targets.restore, "MSBuildGraphRestore")
    env.expect.that_collection(restore.inputs.to_list()).not_contains(inputs[0])
    env.expect.that_bool("RULES_MSBUILD_GRAPH_APPHOST" in restore.env).equals(False)

def _launchers(env, targets, windows, native_helper):
    root = "tests/analysis/target-sdk/"
    dotnet = root + ("dotnet.exe" if windows else "dotnet")
    console = root + "sdk/11.0.101/vstest.console.dll"
    for key in ["sync", "explain", "mtp", "vstest"]:
        target = getattr(targets, key)
        runfiles = runfile_paths(target)
        env.expect.that_collection(runfiles).not_contains("tests/analysis/dotnet")
        env.expect.that_collection(runfiles).not_contains("tests/analysis/sdk.txt")
        if key != "explain" or not native_helper:
            env.expect.that_collection(runfiles).contains(dotnet)
        if key in ["sync", "vstest"]:
            env.expect.that_collection(runfiles).contains(console)
        else:
            env.expect.that_collection(runfiles).not_contains(console)
        if key == "vstest":
            env.expect.that_str(request(target, ".launch.json")["testOptions"]["runner"]).equals("_main/" + console)
        if windows and native_helper:
            if key == "sync":
                env.expect.that_str(target[RunEnvironmentInfo].environment["DOTNET_ReadyToRun"]).equals("0")
            install = action(target, "MSBuildNativeLauncher")
            env.expect.that_str(install.argv[0]).contains("tests/analysis/dotnet")
            env.expect.that_str(install.argv[2]).contains("tests/analysis/launcher-template.txt")
        elif windows:
            shell = action(target, "MSBuildShellLauncher")
            env.expect.that_collection(shell.argv).contains("bash_bin_path=C:/Program Files/Git/bin/bash.exe")
        if key == "sync":
            continue
        if native_helper:
            env.expect.that_collection(runfiles).not_contains("tests/analysis/Runner.dll")
            if not windows:
                env.expect.that_collection(runfiles).contains("tests/analysis/launcher-template.txt")
        else:
            env.expect.that_collection(runfiles).contains("tests/analysis/Runner.dll")

def _legacy_windows_init(env, target):
    env.expect.that_collection(action(target, "MSBuildShellLauncher").argv).contains("bash_bin_path=C:/Program Files/Git/bin/bash.exe")
    env.expect.that_collection(runfile_paths(target)).contains("tests/analysis/target-sdk/dotnet.exe")

def cross_launcher_tests(name):
    """Analyze SDK-backed launchers with a Linux ARM64 execution platform.

    Args:
        name: Prefix of the shared launcher fixtures.

    Returns:
        Analysis tests to include in the launcher suite.
    """
    _target_files(
        name = name + "_target_files",
        outs = ["target-sdk/apphost", "target-sdk/dotnet", "target-sdk/dotnet.exe", "target-sdk/sdk/11.0.101/vstest.console.dll"],
        tags = ["manual"],
    )
    tests = []
    targets = {
        "sync": "//:init",
        "explain": ":" + name + "_explain",
        "mtp": ":" + name + "_mtp_target_runtime",
        "vstest": ":" + name + "_sdk_runner",
    }
    sh_toolchain(name = name + "_posix_shell", path = "/bin/bash", launcher = ":launcher-template.txt", tags = ["manual"])
    native.toolchain(name = name + "_posix_toolchain", toolchain = ":" + name + "_posix_shell", toolchain_type = SHELL_TOOLCHAIN)
    for rid, os, cpu, native_helper in [
        ("osx-arm64", "osx", "aarch64", True),
        ("osx-x64", "osx", "x86_64", False),
        ("win-arm64", "windows", "aarch64", False),
        ("win-x64", "windows", "x86_64", True),
    ]:
        prefix = name + "_cross_" + rid.replace("-", "_")
        native.platform(name = prefix + "_platform", constraint_values = ["@platforms//os:" + os, "@platforms//cpu:" + cpu])
        windows = os == "windows"
        host = "target-sdk/dotnet.exe" if windows else "target-sdk/dotnet"
        sdk = dict(dotnet = host, runtime_identifier = rid)
        msbuild_sdk(name = prefix, files = [host, "target-sdk/sdk/11.0.101/vstest.console.dll"], sdk_version = "11.0.101", runtime_version = "11.0.1", **sdk)
        toolchains = [":" + prefix + "_runtime_registered", ":" + name + "_unified_linux_arm64", ":" + name + "_maker_toolchain"]
        if rid == "win-x64":
            # A unified worker cannot add Init support to a legacy target launcher.
            legacy = toolchains + [":" + name + "_legacy_win_x64_target", ":" + name + "_toolchain"]
            analysis_test(
                name = prefix + "_legacy_init_test",
                target = targets["sync"],
                config_settings = platform_config(":" + prefix + "_platform", ":" + name + "_unix_arm64", legacy, False),
                impl = _legacy_windows_init,
            )
            tests.append(prefix + "_legacy_init_test")
        if native_helper:
            msbuild_native_tools(name = prefix + "_helper", runtime_identifier = rid, artifact_tools = ":launcher-template.txt")
            toolchains.append(":" + prefix + "_helper_target")
        settings = platform_config(":" + prefix + "_platform", ":" + name + "_unix_arm64", toolchains + [":" + name + "_toolchain"], False)
        analysis_test(
            name = prefix + "_test",
            targets = targets,
            config_settings = settings,
            impl = lambda env, targets, win = windows, helper = native_helper: _launchers(env, targets, win, helper),
        )
        tests.append(prefix + "_test")
        if rid == "osx-arm64":
            sdk_apphost(name = prefix + "_apphost", template = "target-sdk/apphost", sdk_version = "11.0.101", runtime_identifier = rid)
            native.toolchain(
                name = prefix + "_apphost_toolchain",
                toolchain = ":" + prefix + "_apphost",
                toolchain_type = "//msbuild:apphost_toolchain_type",
                target_compatible_with = ["@platforms//os:osx", "@platforms//cpu:aarch64"],
            )
            analysis_test(
                name = prefix + "_apphost_test",
                targets = {"graph": ":graph", "restore": ":safe_restore"},
                config_settings = settings | platform_config(toolchains = [":" + prefix + "_apphost_toolchain"]),
                impl = lambda env, targets, platform = rid: _apphost(env, targets, platform),
            )
            tests.append(prefix + "_apphost_test")
        if rid == "osx-x64":
            msbuild_sdk(name = prefix + "_old", files = [host], sdk_version = "10.0.400", runtime_version = "10.0.11", **sdk)
            mismatch = settings | platform_config(toolchains = [":" + prefix + "_old_runtime_registered"])
            failure_test(prefix + "_mismatch_test", targets["sync"], "requires the same SDK version", mismatch)
            tests.append(prefix + "_mismatch_test")
        if windows and not native_helper:
            no_bash = settings | platform_config(toolchains = toolchains + [":" + name + "_posix_toolchain"])
            failure_test(prefix + "_no_bash_test", targets["explain"], "set BAZEL_SH to bash.exe", no_bash)
            tests.append(prefix + "_no_bash_test")
    return tests
