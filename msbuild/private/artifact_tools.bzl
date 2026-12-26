"""Execution tools shared by bootstrap, graph and artifact actions."""

load(":paths.bzl", "TOOLCHAIN", "runfile")

OPTIONAL_SDK_TOOLCHAIN = config_common.toolchain_type(TOOLCHAIN, mandatory = False)
ARTIFACT_TOOLCHAINS = [OPTIONAL_SDK_TOOLCHAIN]

def artifact_action(ctx, arguments, inputs, transitive = [], managed = False, launcher = False, **kwargs):
    """Run the selected ArtifactTools implementation.

    Args:
        ctx: Rule context.
        arguments: ArtifactTools command and parameters.
        inputs: Direct request and data files.
        transitive: Additional input depsets.
        **kwargs: Remaining ctx.actions.run options.
    """
    sdk = ctx.toolchains[TOOLCHAIN]
    if sdk == None:
        fail("No MSBuild SDK toolchain is registered for this execution platform")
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
