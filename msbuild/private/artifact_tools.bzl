"""Execution tools shared by bootstrap, graph and artifact actions."""

load(":defaults.bzl", "ACTION_ENV")
load(":paths.bzl", "RUNTIME_TOOLCHAIN", "TOOLCHAIN")

LAUNCH_TOOLCHAINS = [
    config_common.toolchain_type(RUNTIME_TOOLCHAIN, mandatory = False),
]
OPTIONAL_SDK_TOOLCHAIN = config_common.toolchain_type(TOOLCHAIN, mandatory = False)
ARTIFACT_TOOLCHAINS = [OPTIONAL_SDK_TOOLCHAIN]

def artifact_action(ctx, arguments, inputs, transitive = [], extra_tools = [], env = {}, **kwargs):
    """Run the selected ArtifactTools implementation.

    Args:
        ctx: Rule context.
        arguments: ArtifactTools command and parameters.
        inputs: Direct request and data files.
        transitive: Additional input depsets.
        extra_tools: Additional execution-platform tools invoked by ArtifactTools.
        env: Additional action-specific environment variables.
        **kwargs: Remaining ctx.actions.run options.
    """
    runtime = depset()
    sdk = ctx.toolchains[TOOLCHAIN]
    if sdk == None:
        fail("No MSBuild SDK toolchain is registered for this execution platform")
    toolchain = TOOLCHAIN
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
        **kwargs
    )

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
