"""Execution tools shared by bootstrap, graph and artifact actions."""

load(":paths.bzl", "TOOLCHAIN", "runfile")

OPTIONAL_SDK_TOOLCHAIN = config_common.toolchain_type(TOOLCHAIN, mandatory = False)
ARTIFACT_TOOLCHAINS = [OPTIONAL_SDK_TOOLCHAIN]

def artifact_action(ctx, arguments, inputs, transitive = [], **kwargs):
    """Run the selected ArtifactTools implementation.

    Args:
        ctx: Rule context.
        arguments: ArtifactTools command and parameters.
        inputs: Direct request and data files.
        transitive: Additional input depsets.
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
        tools = runtime,
        arguments = arguments,
        inputs = depset(inputs, transitive = transitive),
        **kwargs,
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

def require_target_sdk(ctx, tc, purpose):
    """Reject launchers that would ship execution SDK files for a different OS or CPU.

    Args:
        ctx: Launcher rule context.
        tc: Optional execution SDK toolchain.
        purpose: Name of the requested command or option.
    """
    if tc == None:
        fail(purpose + " requires a registered MSBuild SDK toolchain")
    if not _matches_target(ctx, tc.runtime_identifier):
        fail("%s requires an SDK matching the target OS and CPU (execution SDK runtime_identifier = %r)" % (purpose, tc.runtime_identifier))
