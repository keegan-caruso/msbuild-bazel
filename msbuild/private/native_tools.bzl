"""Execution tools shared by bootstrap, graph and artifact actions."""

load(":defaults.bzl", "ACTION_ENV")
load(":paths.bzl", "RUNTIME_TOOLCHAIN", "TOOLCHAIN", "runfile")

NATIVE_TOOLS_TYPE = Label("//msbuild:native_tools_type")
NATIVE_TOOLS = config_common.toolchain_type(NATIVE_TOOLS_TYPE, mandatory = False)
_TARGET_TOOLS_TYPE = Label("//msbuild:target_native_tools_type")
LAUNCH_TOOLCHAINS = [
    config_common.toolchain_type(_TARGET_TOOLS_TYPE, mandatory = False),
    config_common.toolchain_type(RUNTIME_TOOLCHAIN, mandatory = False),
]
OPTIONAL_SDK_TOOLCHAIN = config_common.toolchain_type(TOOLCHAIN, mandatory = False)
ARTIFACT_TOOLCHAINS = [NATIVE_TOOLS, OPTIONAL_SDK_TOOLCHAIN]

def build_launcher(ctx):
    tools = ctx.toolchains[NATIVE_TOOLS_TYPE]
    return tools.launcher if tools else None

def unified_native_tools(ctx):
    """Return whether the bound native toolchain uses unified ArtifactTools."""
    tools = ctx.toolchains[NATIVE_TOOLS_TYPE]
    return bool(tools and getattr(tools, "unified", False))

def unified_artifact_tools(ctx):
    """Return the native ArtifactTools binary when unified native tools are bound."""
    tools = ctx.toolchains[NATIVE_TOOLS_TYPE]
    return tools.artifact_tools if tools and getattr(tools, "unified", False) else None

def artifact_action(ctx, arguments, inputs, transitive = [], mode = "artifact_tools", extra_tools = [], env = {}, controller = None, **kwargs):
    """Run the selected ArtifactTools implementation.

    Args:
        ctx: Rule context.
        arguments: ArtifactTools command and parameters.
        inputs: Direct request and data files.
        transitive: Additional input depsets.
        mode: Select "artifact_tools", "launcher", or "unified" for commands that
            require unified native tools or the in-tree managed helper. Use "managed" for in-tree changes.
        extra_tools: Additional execution-platform tools invoked by ArtifactTools.
        env: Additional action-specific environment variables.
        controller: Explicit SDK for actions that produce the registered SDK.
        **kwargs: Remaining ctx.actions.run options.
    """
    tools = ctx.toolchains[NATIVE_TOOLS_TYPE]
    if mode not in ["artifact_tools", "launcher", "unified", "managed"]:
        fail("Unknown ArtifactTools action mode: " + repr(mode))
    toolchain = NATIVE_TOOLS_TYPE
    runtime = depset()
    if tools and mode == "launcher":
        executable = tools.launcher
    elif tools and (mode == "artifact_tools" or mode == "unified" and getattr(tools, "unified", False)):
        executable = tools.artifact_tools
    else:
        sdk = controller or ctx.toolchains[TOOLCHAIN]
        if sdk == None:
            fail("No ArtifactTools native helper or MSBuild SDK toolchain is registered for this execution platform")
        toolchain = None if controller else TOOLCHAIN
        executable = sdk.dotnet
        arguments = [sdk.runner.path] + arguments
        runtime = depset([sdk.runner], transitive = [sdk.runtime, sdk.runner_support])
    ctx.actions.run(
        executable = executable,
        toolchain = toolchain,
        env = env | ACTION_ENV,
        tools = depset(extra_tools, transitive = [runtime]),
        arguments = arguments,
        inputs = depset(inputs, transitive = transitive),
        **kwargs,
    )

def controller_attrs():
    """Require a bootstrap SDK independently of consumer toolchain resolution."""
    return {"controller": attr.label(cfg = "exec", providers = [platform_common.ToolchainInfo], mandatory = True)}

def controller_labels(controller):
    """Bind a producer to the bootstrap SDK repository's managed helper."""
    label = controller.same_package_label("sdk_toolchain") if type(controller) == "Label" else controller + "sdk_toolchain"
    return {"controller": label}

def controller_action(ctx, **kwargs):
    """Use the controller SDK before a source-built compiler is available.

    Args:
        ctx: Rule with controller_attrs and NATIVE_TOOLS.
        **kwargs: artifact_action arguments, including inputs and outputs.
    """
    artifact_action(ctx, mode = "managed", controller = ctx.attr.controller[platform_common.ToolchainInfo], **kwargs)

_OS_CONSTRAINTS = {
    "linux": "_launcher_linux_constraint",
    "osx": "_launcher_osx_constraint",
    "win": "_launcher_windows_constraint",
}

_CPU_CONSTRAINTS = {
    "x64": "_launcher_x64",
    "arm64": "_launcher_arm64",
}

def _matches_target(ctx, rid):
    if "-" not in rid:
        return False
    os_name, cpu_name = rid.split("-", 1)
    os_attr = _OS_CONSTRAINTS.get(os_name)
    cpu_attr = _CPU_CONSTRAINTS.get(cpu_name)
    return bool(os_attr and cpu_attr and
                ctx.target_platform_has_constraint(getattr(ctx.attr, os_attr)[platform_common.ConstraintValueInfo]) and
                ctx.target_platform_has_constraint(getattr(ctx.attr, cpu_attr)[platform_common.ConstraintValueInfo]))

def managed_launcher_env(ctx, tc):
    """Use portable IL for SDK dependencies compiled on another platform.

    Args:
        ctx: Launcher rule context.
        tc: Execution SDK that supplied the adapter's dependencies.

    Returns:
        Environment overrides for the target launcher only.
    """

    # The worker SDK copies ReadyToRun images (e.g. System.CommandLine)
    # beside the portable adapter. A foreign CLR cannot load their native code.
    return {} if _matches_target(ctx, tc.runtime_identifier) else {"DOTNET_ReadyToRun": "0"}

def target_sdk(ctx, tc, purpose):
    """Select the SDK runfiles for a launcher, never the worker's foreign host.

    Args:
        ctx: Launcher rule context.
        tc: Execution SDK used to build the portable managed tools.
        purpose: Name of the requested command or option.

    Returns:
        SDK files, version, dotnet and runtime for the target.
    """
    if tc == None:
        fail(purpose + " requires a registered MSBuild SDK toolchain")
    if _matches_target(ctx, tc.runtime_identifier):
        return tc
    runtime = ctx.toolchains[RUNTIME_TOOLCHAIN]
    host = getattr(runtime, "sdk_host", None)
    if not host or not _matches_target(ctx, host.runtime_identifier):
        fail("%s requires an SDK matching the target OS and CPU (execution SDK runtime_identifier = %r)" % (purpose, tc.runtime_identifier))
    if host.product.sdk_version != tc.sdk_version:
        fail("%s requires the same SDK version on the execution and target platforms" % purpose)
    direct = host.runfiles_host
    runtime_host = getattr(runtime.runtime, "runfiles_host", None)
    return struct(
        dotnet = direct.dotnet,
        sdk = direct.files,
        sdk_version = host.product.sdk_version,
        runtime = runtime_host.files if runtime_host and runtime_host.dotnet == direct.dotnet else direct.files,
    )

def target_native_tools(ctx):
    """Select a target helper, retaining single-platform custom registrations.

    Args:
        ctx: Rule context.

    Returns:
        Matching native toolchain, or None for the managed fallback.
    """
    tools = ctx.toolchains[_TARGET_TOOLS_TYPE]
    if not tools:
        tools = ctx.toolchains[NATIVE_TOOLS_TYPE]

        # Matching OS and CPU do not imply matching libc. Never bypass a
        # failed target ABI check by reusing the worker's release binary.
        if tools and getattr(tools, "requires_target_registration", False):
            return None
    return tools if tools and _matches_target(ctx, tools.rid) else None

def windows_tools(ctx):
    """Select a Windows launcher for the target platform.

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

    # The PE is data. Only the execution-platform helper runs the copy.
    artifact_action(
        ctx,
        mode = "launcher",
        arguments = ["install", source.path, executable.path],
        inputs = [source],
        outputs = [executable],
        mnemonic = "MSBuildNativeLauncher",
    )

    # Bazel emits an empty _main/.runfile entry for external-only trees.
    # Give the main workspace a real file for manifest-only PE launchers.
    aliases = {".rules_msbuild/" + runfile(ctx, request): request} if request.short_path.startswith("../") else {}
    runfiles = ctx.runfiles(files = inputs + [request, executable], transitive_files = transitive, symlinks = aliases)
    return [
        DefaultInfo(executable = executable, files = outputs, runfiles = runfiles),
        RunEnvironmentInfo(environment = dict(environment, RULES_MSBUILD_LAUNCH_REQUEST = runfile(ctx, request))),
    ]
