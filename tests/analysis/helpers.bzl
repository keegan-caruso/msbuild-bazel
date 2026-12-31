"""Shared analysis assertions; fixtures never execute an MSBuild action."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("@rules_testing//lib:truth.bzl", "matching")
load("@rules_testing//lib:util.bzl", "TestingAspectInfo")

# The analysis-only SDK has a fixed linux-arm64 runtime identifier.
FAKE_SDK_PLATFORM = {"//command_line_option:platforms": str(Label(":native_launcher_unix_arm64"))}

def action(target, mnemonic = "MSBuildGraph"):
    matches = [a for a in target[TestingAspectInfo].actions if a.mnemonic == mnemonic]
    if len(matches) != 1:
        fail("Expected one %s action, found %s" % (mnemonic, len(matches)))
    return matches[0]

def request(target, suffix = ".request.json"):
    matches = [a for a in target[TestingAspectInfo].actions if a.mnemonic == "FileWrite" and any([f.basename.endswith(suffix) for f in a.outputs.to_list()])]
    if len(matches) != 1:
        fail("Expected one request: " + suffix)
    return json.decode(matches[0].content)

def paths(files):
    return [f.short_path for f in files.to_list()]

def action_names(target):
    return [a.mnemonic for a in target[TestingAspectInfo].actions]

def runfile_paths(target):
    return paths(target[DefaultInfo].default_runfiles.files)

def _assert_paths(env, actual, include, exclude):
    subject = env.expect.that_collection(actual)
    if include:
        subject.contains_at_least(include)
    for path in exclude:
        subject.not_contains(path)

def assert_inputs(env, target, include = [], exclude = [], mnemonic = "MSBuildGraph"):
    """Check input short paths and return the action for further assertions."""
    step = action(target, mnemonic)
    _assert_paths(env, paths(step.inputs), include, exclude)
    return step

def assert_runfiles(env, target, include = [], exclude = []):
    _assert_paths(env, runfile_paths(target), include, exclude)

def assert_env(env, step, expected, absent = []):
    for key, value in expected.items():
        env.expect.that_str(step.env[key]).equals(value)
    for key in absent:
        env.expect.that_bool(key in step.env).equals(False)

def platform_config(target = None, execution = None, toolchains = None, native_helpers = None):
    """Build transition settings for a launcher or SDK probe.

    Args:
        target: Target platform label.
        execution: Extra execution platform label.
        toolchains: Extra toolchain labels in resolution order.
        native_helpers: Optional native helper flag.

    Returns:
        Configuration settings for analysis_test.
    """
    settings = {}
    if target:
        settings["//command_line_option:platforms"] = str(Label(target))
    if execution:
        settings["//command_line_option:extra_execution_platforms"] = [str(Label(execution))]
    if toolchains != None:
        settings["//command_line_option:extra_toolchains"] = [str(Label(tool)) for tool in toolchains]
    if native_helpers != None:
        settings[str(Label("//msbuild:native_helpers"))] = native_helpers
    return settings

UNIFIED_TOOLS = [":native_launcher_unified_" + rid for rid in ["osx", "linux_arm64", "linux_x64"]]

def dual_mode_test(name, impl, target = None, targets = None):
    """Run a staging assertion with the managed and unified tools."""
    for unified in [False, True]:
        attrs = {"target": target} if target else {"targets": targets(unified)}
        analysis_test(
            name = name.format(mode = "unified" if unified else "managed"),
            config_settings = platform_config(toolchains = UNIFIED_TOOLS if unified else [], native_helpers = False),
            impl = lambda env, subject, unified = unified: impl(env, subject, unified),
            **attrs,
        )

def expose_output_groups(name, groups, prefix = None):
    for group in groups:
        native.filegroup(name = (prefix or name) + "_" + group, srcs = [":" + name], output_group = group, tags = ["manual"])

def failure_test(name, target, message, config_settings = {}):
    analysis_test(
        name = name,
        target = target,
        config_settings = config_settings,
        expect_failure = True,
        impl = lambda env, subject: env.expect.that_target(subject).failures().contains_predicate(matching.contains(message)),
    )

def failure_cases(name, fixture, common, cases, prefix = ""):
    """Declare invalid fixtures and assert each diagnostic independently."""
    for case, attrs, message in cases:
        fixture(name = prefix + case, **(common | attrs))
        failure_test(name + "_" + case, ":" + prefix + case, message)

def fixture_files(ctx, files = [], trees = []):
    """Create inert SDK artifacts under the fixture name.

    Args:
        ctx: Fixture rule context.
        files: Relative file paths.
        trees: Relative tree paths.

    Returns:
        Artifacts keyed by their relative paths.
    """
    root = ctx.label.name + "/"
    outputs = {}
    for path in files:
        file = ctx.actions.declare_file(root + path)
        ctx.actions.write(file, "#!/bin/sh\n" if path == "dotnet" else "", is_executable = path in ["dotnet", "dotnet.exe"])
        outputs[path] = file
    for path in trees:
        tree = ctx.actions.declare_directory(root + path)
        ctx.actions.run_shell(outputs = [tree], arguments = [tree.path], command = 'mkdir -p "$1"')
        outputs[path] = tree
    return outputs

def _synthetic_sdk(ctx):
    host = "dotnet.exe" if ctx.attr.windows else "dotnet"
    runtime = [host, "host/fxr/mock", "shared/Microsoft.NETCore.App/mock"]
    extra = ["sdk/11.0.101/space directory/reference file.dll"] if ctx.attr.windows else ["sdk/11.0.101/mock.targets", "LICENSE.txt"]
    files = fixture_files(ctx, runtime + extra)
    return [
        DefaultInfo(files = depset(files.values()), executable = files[host]),
        OutputGroupInfo(dotnet = depset([files[host]]), host_runtime = depset([files[path] for path in runtime])),
    ]

synthetic_sdk = rule(implementation = _synthetic_sdk, attrs = {"windows": attr.bool()}, executable = True)
