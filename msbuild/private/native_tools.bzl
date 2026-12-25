"""Execution tools shared by bootstrap, graph and artifact actions."""

load(":paths.bzl", "TOOLCHAIN", "runfile")

_TYPE = Label("//msbuild:native_tools_type")
NATIVE_TOOLS = config_common.toolchain_type(_TYPE, mandatory = False)
OPTIONAL_SDK_TOOLCHAIN = config_common.toolchain_type(TOOLCHAIN, mandatory = False)
ARTIFACT_TOOLCHAINS = [NATIVE_TOOLS, OPTIONAL_SDK_TOOLCHAIN]

def build_launcher(ctx):
    tools = ctx.toolchains[_TYPE]
    return tools.launcher if tools else None

def unified_native_tools(ctx):
    """Return whether the bound native toolchain uses unified ArtifactTools."""
    tools = ctx.toolchains[_TYPE]
    return bool(tools and getattr(tools, "unified", False))

def artifact_action(ctx, arguments, inputs, transitive = [], managed = False, **kwargs):
    """Run the selected ArtifactTools implementation.

    Args:
        ctx: Rule context.
        arguments: ArtifactTools command and parameters.
        inputs: Direct request and data files.
        transitive: Additional input depsets.
        managed: Require the in-tree helper for features absent from legacy releases.
        **kwargs: Remaining ctx.actions.run options.
    """
    tools = ctx.toolchains[_TYPE]
    if tools and (not managed or getattr(tools, "unified", False)):
        executable = tools.artifact_tools
    else:
        sdk = ctx.toolchains[TOOLCHAIN]
        if sdk == None:
            fail("No ArtifactTools native helper or MSBuild SDK toolchain is registered for this execution platform")
        executable = sdk.dotnet
        arguments = [sdk.runner.path] + arguments
        inputs = inputs + [sdk.runner]
        transitive = transitive + [sdk.runtime, sdk.runner_support]
    ctx.actions.run(executable = executable, arguments = arguments, inputs = depset(inputs, transitive = transitive), **kwargs)

def windows_tools(ctx):
    """Select a Windows launcher only when execution and target OS and CPU agree.

    Args:
        ctx: Rule context.

    Returns:
        Matching native toolchain, or None for the shell fallback.
    """
    tools = ctx.toolchains[_TYPE]
    if not tools or not ctx.target_platform_has_constraint(ctx.attr._launcher_windows_constraint[platform_common.ConstraintValueInfo]):
        return None
    for rid, cpu in [("win-x64", ctx.attr._launcher_x64), ("win-arm64", ctx.attr._launcher_arm64)]:
        if tools.rid == rid and ctx.target_platform_has_constraint(cpu[platform_common.ConstraintValueInfo]):
            return tools
    return None

def windows_launcher(ctx, tools, request, inputs, transitive, outputs = None, environment = {}, tool = None):
    """Expose an unchanged PE and its runfile request to Bazel run or test.

    Args:
        ctx: Rule context.
        tools: Compatible native toolchain.
        request: Launch configuration file.
        inputs: Runfile inputs.
        transitive: Additional runfile depset.
        outputs: Default rule outputs if distinct from the launcher.
        environment: Extra test environment.
        tool: Explicit native helper ("artifact_tools" or "launcher").

    Returns:
        Executable and launch environment providers.
    """
    executable = ctx.actions.declare_file(ctx.label.name + ".exe")
    if tool == "launcher":
        source = tools.launcher
    elif tool == "artifact_tools" or outputs != None:
        source = tools.artifact_tools
    else:
        source = tools.launcher
    ctx.actions.run(
        executable = tools.launcher,
        arguments = ["install", source.path, executable.path],
        inputs = [source],
        outputs = [executable],
        mnemonic = "MSBuildNativeLauncher",
    )

    # Bazel emits an empty _main/.runfile entry for external-only trees.
    # Give the main workspace a real file for manifest-only PE launchers.
    aliases = {".rules_msbuild/" + runfile(ctx, request): request} if request.short_path.startswith("../") else {}
    runfiles = ctx.runfiles(files = inputs + [request], transitive_files = transitive, symlinks = aliases)
    return [
        DefaultInfo(executable = executable, files = outputs, runfiles = runfiles),
        RunEnvironmentInfo(environment = dict(environment, RULES_MSBUILD_LAUNCH_REQUEST = runfile(ctx, request))),
    ]
