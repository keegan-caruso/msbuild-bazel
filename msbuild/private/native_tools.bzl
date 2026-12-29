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

def unified_artifact_tools(ctx):
    """Return the native ArtifactTools binary when unified native tools are bound."""
    tools = ctx.toolchains[_TYPE]
    return tools.artifact_tools if tools and getattr(tools, "unified", False) else None

def artifact_action(ctx, arguments, inputs, transitive = [], mode = "artifact_tools", controller = None, **kwargs):
    """Run the selected ArtifactTools implementation.

    Args:
        ctx: Rule context.
        arguments: ArtifactTools command and parameters.
        inputs: Direct request and data files.
        transitive: Additional input depsets.
        mode: Select "artifact_tools", "launcher", or "unified" for commands that
            require unified native tools or the in-tree managed helper. Use "managed" for in-tree changes.
        controller: Explicit downloaded SDK provider for bootstrap actions that cannot resolve the SDK toolchain.
        **kwargs: Remaining ctx.actions.run options.
    """
    tools = ctx.toolchains[_TYPE] if controller == None else None
    if mode not in ["artifact_tools", "launcher", "unified", "managed"]:
        fail("Unknown ArtifactTools action mode: " + repr(mode))
    if tools and mode == "launcher":
        executable = tools.launcher
    elif tools and (mode == "artifact_tools" or mode == "unified" and getattr(tools, "unified", False)):
        executable = tools.artifact_tools
    else:
        sdk = controller if controller != None else ctx.toolchains[TOOLCHAIN]
        if sdk == None:
            fail("No ArtifactTools native helper or MSBuild SDK toolchain is registered for this execution platform")
        executable = sdk.dotnet
        arguments = [sdk.runner.path] + arguments
        inputs = inputs + [sdk.runner]
        transitive = transitive + [sdk.runtime, sdk.runner_support]
    ctx.actions.run(executable = executable, arguments = arguments, inputs = depset(inputs, transitive = transitive), **kwargs)

_OS_CONSTRAINTS = {
    "linux": "_launcher_linux_constraint",
    "osx": "_launcher_osx_constraint",
    "win": "_launcher_windows_constraint",
}

_CPU_CONSTRAINTS = {
    "x64": "_launcher_x64",
    "arm64": "_launcher_arm64",
}

def target_native_tools(ctx):
    """Select native tools only when execution and target OS and CPU agree.

    Args:
        ctx: Rule context.

    Returns:
        Matching native toolchain, or None when unavailable or cross-targeted.
    """
    tools = ctx.toolchains[_TYPE]
    if not tools or "-" not in tools.rid:
        return None
    os_name, cpu_name = tools.rid.split("-", 1)
    os_attr = _OS_CONSTRAINTS.get(os_name)
    cpu_attr = _CPU_CONSTRAINTS.get(cpu_name)
    if not os_attr or not cpu_attr:
        return None
    if (ctx.target_platform_has_constraint(getattr(ctx.attr, os_attr)[platform_common.ConstraintValueInfo]) and
        ctx.target_platform_has_constraint(getattr(ctx.attr, cpu_attr)[platform_common.ConstraintValueInfo])):
        return tools
    return None

def windows_tools(ctx):
    """Select a Windows launcher only when execution and target OS and CPU agree.

    Args:
        ctx: Rule context.

    Returns:
        Matching native toolchain, or None for the shell fallback.
    """
    tools = target_native_tools(ctx)
    return tools if tools and tools.rid.startswith("win-") else None

def windows_launcher(ctx, tools, request, inputs, transitive, tool, outputs = None, environment = {}):
    """Expose an unchanged PE and its runfile request to Bazel run or test.

    Args:
        ctx: Rule context.
        tools: Compatible native toolchain.
        request: Launch configuration file.
        inputs: Runfile inputs.
        transitive: Additional runfile depset.
        tool: Explicit native helper ("artifact_tools" or "launcher").
        outputs: Default rule outputs if distinct from the launcher.
        environment: Extra test environment.

    Returns:
        Executable and launch environment providers.
    """
    executable = ctx.actions.declare_file(ctx.label.name + ".exe")
    if tool == "launcher":
        source = tools.launcher
    elif tool == "artifact_tools":
        source = tools.artifact_tools
    else:
        fail("Unknown Windows launcher tool: " + repr(tool))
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
