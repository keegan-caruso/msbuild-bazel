"""Source and native tools use a separate payload from ordinary graph actions."""

load(":artifact_tools.bzl", "managed_action")
load(":paths.bzl", "TOOLCHAIN")

SOURCE_TOOLCHAINS = [TOOLCHAIN]

def _source_tool(sdk):
    if not sdk.source_runner:
        fail("Source builds require an SDK with SourceTools")
    return struct(
        dotnet = sdk.dotnet,
        runtime = sdk.runtime,
        runner = sdk.source_runner,
        runner_support = sdk.source_runner_support,
    )

def source_tool(ctx):
    """Select SourceTools on the resolved execution SDK."""
    return _source_tool(ctx.toolchains[TOOLCHAIN])

def source_action(ctx, **kwargs):
    """Run SourceTools with the registered SDK."""
    managed_action(ctx, source_tool(ctx), TOOLCHAIN, **kwargs)

def controller_tool(ctx):
    """Select SourceTools before the produced SDK is available."""
    return _source_tool(ctx.attr.controller[platform_common.ToolchainInfo])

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
        ctx: Rule with controller_attrs.
        **kwargs: Managed action arguments, including inputs and outputs.
    """
    managed_action(ctx, controller_tool(ctx), None, **kwargs)
