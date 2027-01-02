"""Build and run SourceTools independently of the SDK's graph helpers."""

load("//msbuild/private:artifact_tools.bzl", "managed_action")
load("//msbuild/private:sdk_bootstrap.bzl", "bootstrap_project")

_TOOLCHAIN = Label("//msbuild:toolchain_type")
SOURCE_TOOLCHAINS = [_TOOLCHAIN]
_SOURCE_FILES = [
    "SourceTools.dll",
    "SourceTools.deps.json",
    "SourceTools.runtimeconfig.json",
    "System.CommandLine.dll",
]
_SourceToolInfo = provider("SourceTools and its execution SDK runtime.", fields = ["dotnet", "runtime", "runner", "runner_support"])

def source_attrs():
    """Declare the complete SourceTools project for a bootstrap action."""
    return {
        "_source_project": attr.label(default = Label("//tools/SourceTools:SourceTools.csproj"), allow_single_file = True),
        "_source_files": attr.label(default = Label("//tools/SourceTools:sources")),
    }

def _bootstrap(ctx, sdk):
    outputs = [ctx.actions.declare_file(ctx.label.name + ".tools/" + name) for name in _SOURCE_FILES]
    bootstrap_project(
        ctx,
        sdk.dotnet,
        ctx.file._source_project,
        ctx.attr._source_files[DefaultInfo].files,
        outputs,
        "MSBuildSourceToolsBootstrap",
        sdk_version = sdk.sdk_version,
        path_map = True,
        sdk_files = sdk.managed,
    )
    return _SourceToolInfo(
        dotnet = sdk.dotnet,
        runtime = sdk.runtime,
        runner = outputs[0],
        runner_support = depset(outputs[1:]),
    )

def source_action(ctx, **kwargs):
    """Bootstrap a standalone native preparation action on its execution SDK."""
    managed_action(ctx, _bootstrap(ctx, ctx.toolchains[_TOOLCHAIN]), _TOOLCHAIN, **kwargs)

def _controller(ctx):
    tool = _bootstrap(ctx, ctx.attr.sdk[platform_common.ToolchainInfo])
    return [tool, DefaultInfo(files = depset([tool.runner], transitive = [tool.runner_support]))]

# All stages of a producer share one bootstrap. Resolving the registered SDK
# here could select the very compiler those stages are still building.
source_controller = rule(
    implementation = _controller,
    attrs = source_attrs() | {
        "sdk": attr.label(cfg = "exec", providers = [platform_common.ToolchainInfo], mandatory = True),
    },
)

def controller_attrs():
    """Require a source controller independently of SDK toolchain resolution."""
    return {"controller": attr.label(cfg = "exec", providers = [_SourceToolInfo], mandatory = True)}

def controller_tool(ctx):
    """Select the controller's declared host and SourceTools payload."""
    return ctx.attr.controller[_SourceToolInfo]

def controller_action(ctx, **kwargs):
    """Use the controller SDK before a source-built compiler is available.

    Args:
        ctx: Rule with controller_attrs.
        **kwargs: Managed action arguments, including inputs and outputs.
    """
    managed_action(ctx, controller_tool(ctx), None, **kwargs)
