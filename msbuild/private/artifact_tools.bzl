"""Execution tools shared by bootstrap, graph and artifact actions."""

load(":paths.bzl", "TOOLCHAIN", "runfile")


def artifact_action(ctx, arguments, inputs, transitive = [], managed = False, **kwargs):
    """Run the selected ArtifactTools implementation.

    Args:
        ctx: Rule context.
        arguments: ArtifactTools command and parameters.
        inputs: Direct request and data files.
        transitive: Additional input depsets.
        **kwargs: Remaining ctx.actions.run options.
    """
    sdk = ctx.toolchains[TOOLCHAIN]
    executable = sdk.dotnet
    arguments = [sdk.runner.path] + arguments
    inputs = inputs + [sdk.runner]
    transitive = transitive + [sdk.runtime, sdk.runner_support]
    ctx.actions.run(executable = executable, arguments = arguments, inputs = depset(inputs, transitive = transitive), **kwargs)
