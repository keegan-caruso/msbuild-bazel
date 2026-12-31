"""Runfile and action contracts for Linux workers building foreign launchers."""

load("@rules_shell//shell/toolchains:sh_toolchain.bzl", "sh_toolchain")
load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("@rules_testing//lib:truth.bzl", "matching")
load("//msbuild:native_tools.bzl", "msbuild_native_tools")
load("//msbuild:sdk.bzl", "msbuild_sdk")
load("//msbuild/testing:defs.bzl", "SHELL_TOOLCHAIN")
load(":helpers.bzl", "action", "paths", "request")

def _target_files_impl(ctx):
    for file in ctx.outputs.outs:
        ctx.actions.write(file, "analysis fixture", is_executable = file.basename.startswith("dotnet"))

_target_files = rule(
    implementation = _target_files_impl,
    attrs = {"outs": attr.output_list(mandatory = True)},
)

def _launchers(env, targets, windows, native_helper):
    root = "tests/analysis/target-sdk/"
    dotnet = root + ("dotnet.exe" if windows else "dotnet")
    console = root + "sdk/11.0.101/vstest.console.dll"
    for key in ["sync", "explain", "mtp", "vstest"]:
        target = getattr(targets, key)
        runfiles = paths(target[DefaultInfo].default_runfiles.files)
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

def cross_launcher_tests(name):
    """Analyze SDK-backed launchers with a Linux ARM64 execution platform.

    Args:
        name: Prefix of the shared launcher fixtures.

    Returns:
        Analysis tests to include in the launcher suite.
    """
    _target_files(
        name = name + "_target_files",
        outs = ["target-sdk/dotnet", "target-sdk/dotnet.exe", "target-sdk/sdk/11.0.101/vstest.console.dll"],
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
        msbuild_sdk(
            name = prefix,
            dotnet = host,
            files = [host, "target-sdk/sdk/11.0.101/vstest.console.dll"],
            runtime_identifier = rid,
            sdk_version = "11.0.101",
            runtime_version = "11.0.1",
        )
        toolchains = [
            str(Label(":" + prefix + "_runtime_registered")),
            str(Label(":" + name + "_unified_linux_arm64")),
            str(Label(":" + name + "_maker_toolchain")),
        ]
        if native_helper:
            msbuild_native_tools(name = prefix + "_helper", runtime_identifier = rid, artifact_tools = ":launcher-template.txt")
            toolchains.append(str(Label(":" + prefix + "_helper_target")))
        settings = {
            "//command_line_option:platforms": str(Label(":" + prefix + "_platform")),
            "//command_line_option:extra_execution_platforms": [str(Label(":" + name + "_unix_arm64"))],
            "//command_line_option:extra_toolchains": toolchains + [str(Label(":" + name + "_toolchain"))],
            str(Label("//msbuild:native_helpers")): False,
        }
        analysis_test(
            name = prefix + "_test",
            targets = targets,
            config_settings = settings,
            impl = lambda env, targets, win = windows, helper = native_helper: _launchers(env, targets, win, helper),
        )
        tests.append(prefix + "_test")
        if rid == "osx-x64":
            msbuild_sdk(
                name = prefix + "_old",
                dotnet = host,
                files = [host],
                runtime_identifier = rid,
                sdk_version = "10.0.400",
                runtime_version = "10.0.11",
            )
            analysis_test(
                name = prefix + "_mismatch_test",
                target = targets["sync"],
                config_settings = settings | {"//command_line_option:extra_toolchains": [str(Label(":" + prefix + "_old_runtime_registered"))]},
                expect_failure = True,
                impl = lambda env, target: env.expect.that_target(target).failures().contains_predicate(matching.contains("requires the same SDK version")),
            )
            tests.append(prefix + "_mismatch_test")
        if windows and not native_helper:
            analysis_test(
                name = prefix + "_no_bash_test",
                target = targets["explain"],
                config_settings = settings | {"//command_line_option:extra_toolchains": toolchains + [str(Label(":" + name + "_posix_toolchain"))]},
                expect_failure = True,
                impl = lambda env, target: env.expect.that_target(target).failures().contains_predicate(matching.contains("set BAZEL_SH to bash.exe")),
            )
            tests.append(prefix + "_no_bash_test")
    return tests
