"""Execution tools shared by bootstrap, graph and artifact actions."""

load(":paths.bzl", "TOOLCHAIN")

_TYPE = Label("//msbuild:native_tools_type")
NATIVE_TOOLS = config_common.toolchain_type(_TYPE, mandatory = False)

def build_launcher(ctx):
    tools = ctx.toolchains[_TYPE]
    return tools.launcher if tools else None

def artifact_action(ctx, arguments, inputs, transitive = [], **kwargs):
    """Run the selected ArtifactTools implementation.

    Args:
        ctx: Rule context.
        arguments: ArtifactTools command and parameters.
        inputs: Direct request and data files.
        transitive: Additional input depsets.
        **kwargs: Remaining ctx.actions.run options.
    """
    tools = ctx.toolchains[_TYPE]
    if tools:
        executable = tools.artifact_tools
    else:
        sdk = ctx.toolchains[TOOLCHAIN]
        executable = sdk.dotnet
        arguments = [sdk.runner.path] + arguments
        inputs = inputs + [sdk.runner]
        transitive = transitive + [sdk.runtime, sdk.runner_support]
    ctx.actions.run(executable = executable, arguments = arguments, inputs = depset(inputs, transitive = transitive), **kwargs)
