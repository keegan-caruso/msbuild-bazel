"""Runfile and action contracts for Linux workers building foreign launchers."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild/testing:internal.bzl", "sdk_apphost", "sdk_file_layout", "sdk_runtime", "sdk_runtime_toolchain")
load(":helpers.bzl", "VSTEST_PATH", "action", "failure_test", "fixture_files", "paths", "platform_config", "request", "runfile_paths")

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

def _launchers(env, targets, rid):
    windows = rid.startswith("win-")
    root = "tests/analysis/target-sdk/"
    dotnet = root + ("dotnet.exe" if windows else "dotnet")
    console = root + "sdk/11.0.101/vstest.console.dll"
    for key in ["sync", "explain", "mtp", "vstest"]:
        target = getattr(targets, key)
        runfiles = runfile_paths(target)
        env.expect.that_collection(runfiles).not_contains("tests/analysis/dotnet")
        env.expect.that_collection(runfiles).not_contains("tests/analysis/sdk.txt")
        if key != "explain" or not windows:
            env.expect.that_collection(runfiles).contains(dotnet)
        if key == "sync":
            env.expect.that_collection(runfiles).contains(console)
        else:
            env.expect.that_collection(runfiles).not_contains(console)
        if key == "vstest":
            env.expect.that_collection(runfiles).contains("tests/analysis/vstest_cli.package")
            env.expect.that_str(request(target, ".launch.json")["testOptions"]["runner"]).equals(VSTEST_PATH)
        if windows:
            if key == "sync":
                env.expect.that_bool(request(target, ".launch.json")["portable"]).equals(True)
            install = action(target, "MSBuildWindowsLauncher")
            env.expect.that_str(install.argv[0]).contains("tests/analysis/dotnet")
            env.expect.that_str(install.argv[1]).contains("tests/analysis/Runner.dll")
            env.expect.that_str(install.argv[2]).equals("windows-launcher")
            env.expect.that_str(install.argv[3]).contains(_template(rid))
            env.expect.that_str(install.argv[4]).contains(target.label.name + ".exe")
            env.expect.that_collection([f.path for f in target[DefaultInfo].default_runfiles.files.to_list()]).contains(install.argv[5])
            env.expect.that_collection(runfiles).not_contains("tests/analysis/Runner.dll")
        elif key != "sync":
            env.expect.that_collection(runfiles).contains("tests/analysis/Runner.dll")

def _template(rid):
    return "target-sdk/packs/Microsoft.NETCore.App.Host.%s/11.0.1/runtimes/%s/native/apphost.exe" % (rid, rid)

def _runtime(name, rid, version, template):
    host = "target-sdk/dotnet.exe" if rid.startswith("win-") else "target-sdk/dotnet"
    sdk_file_layout(name = name + "_files", dotnet = host, srcs = [host, "target-sdk/sdk/11.0.101/vstest.console.dll"] + ([_template(rid)] if template else []), tags = ["manual"])
    for runtime in [True, False]:
        sdk_runtime(
            name = name + ("_runtime" if runtime else "_host"),
            dotnet = host,
            files = ":" + name + "_files",
            runtime_identifier = rid,
            runtime_only = runtime,
            sdk_version = "" if runtime else version,
            version = "11.0.1",
            tags = ["manual"],
        )
    sdk_runtime_toolchain(name = name + "_toolchain", runtime = ":" + name + "_runtime", sdk_host = ":" + name + "_host", tags = ["manual"])
    native.toolchain(name = name + "_runtime_registered", toolchain = ":" + name + "_toolchain", toolchain_type = "//msbuild:runtime_toolchain_type", tags = ["manual"])
    return ":" + name + "_runtime_registered"

def _windows_sdk(ctx):
    files = fixture_files(ctx, ["dotnet.exe"], ["host", "shared", "sdk", "packs", "templates"])
    return [DefaultInfo(files = depset(files.values()), executable = files["dotnet.exe"]), OutputGroupInfo(dotnet = depset([files["dotnet.exe"]]))]

windows_sdk = rule(implementation = _windows_sdk, executable = True)

def _tree_launcher(env, targets):
    root = "tests/analysis/windows_sdk/layout/"
    launcher = action(targets.explain, "MSBuildWindowsLauncher")
    env.expect.that_collection(paths(launcher.inputs)).contains(root + "packs")
    env.expect.that_str(launcher.argv[3]).contains(root + _template("win-x64").removeprefix("target-sdk/"))
    runtime = action(targets.runtime, "MSBuildWindowsLauncherRuntime")
    env.expect.that_collection(paths(runtime.inputs)).contains_at_least([root + name for name in ["sdk", "host", "shared"]])
    env.expect.that_collection(paths(runtime.inputs)).not_contains(root + "templates")
    env.expect.that_str(launcher.argv[5]).equals(runtime.outputs.to_list()[0].path)

def cross_launcher_tests(name):
    """Analyze SDK-backed launchers with a Linux ARM64 execution platform.

    Args:
        name: Prefix of the shared launcher fixtures.

    Returns:
        Analysis tests to include in the launcher suite.
    """
    _target_files(
        name = name + "_target_files",
        outs = ["target-sdk/apphost", "target-sdk/dotnet", "target-sdk/dotnet.exe", "target-sdk/sdk/11.0.101/vstest.console.dll", _template("win-x64"), _template("win-arm64")],
        tags = ["manual"],
    )
    tests = []
    targets = {
        "sync": "//:init",
        "explain": ":" + name + "_explain",
        "mtp": ":" + name + "_mtp_target_runtime",
        "vstest": ":" + name + "_locked_runner",
    }
    for rid, os, cpu in [
        ("osx-arm64", "osx", "aarch64"),
        ("osx-x64", "osx", "x86_64"),
        ("win-arm64", "windows", "aarch64"),
        ("win-x64", "windows", "x86_64"),
    ]:
        prefix = name + "_cross_" + rid.replace("-", "_")
        native.platform(name = prefix + "_platform", constraint_values = ["@platforms//os:" + os, "@platforms//cpu:" + cpu])
        runtime = _runtime(prefix, rid, "11.0.101", os == "windows")
        settings = platform_config(":" + prefix + "_platform", ":" + name + "_unix_arm64", [runtime])
        analysis_test(
            name = prefix + "_test",
            targets = targets,
            config_settings = settings,
            impl = lambda env, targets, platform = rid: _launchers(env, targets, platform),
        )
        tests.append(prefix + "_test")
        if rid == "win-x64":
            missing = _runtime(prefix + "_missing", rid, "11.0.101", False)
            failure_test(prefix + "_no_template_test", targets["sync"], "require a matching target SDK with an apphost template", settings | platform_config(toolchains = [missing]))
            tests.append(prefix + "_no_template_test")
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
                config_settings = settings | platform_config(toolchains = [runtime, ":" + prefix + "_apphost_toolchain"]),
                impl = lambda env, targets, platform = rid: _apphost(env, targets, platform),
            )
            tests.append(prefix + "_apphost_test")
        if rid == "osx-x64":
            old = _runtime(prefix + "_old", rid, "10.0.400", False)
            mismatch = settings | platform_config(toolchains = [old])
            failure_test(prefix + "_mismatch_test", targets["sync"], "requires the same SDK version", mismatch)
            tests.append(prefix + "_mismatch_test")
    for native_host in [False, True]:
        sdk = "//tests/analysis/windows_sdk:sdk_"
        runtime = sdk + ("native_runtime" if native_host else "runtime")
        test = name + ("_shared" if native_host else "_cross") + "_tree_sdk"
        windows = ":" + name + "_windows"
        analysis_test(
            name = test,
            targets = {"explain": targets["explain"], "runtime": runtime + "_toolchain"},
            config_settings = platform_config(windows, windows if native_host else ":" + name + "_unix_arm64", [runtime + "_registered"]),
            impl = _tree_launcher,
        )
        tests.append(test)
    return tests
