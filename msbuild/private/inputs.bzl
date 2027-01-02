"""Complete build tool layouts bound to MSBuild task properties."""

load(":paths.bzl", "safe_relative_path")
load(":providers.bzl", "MSBuildBindingInfo", "MSBuildLayoutInfo")

visibility(["//msbuild"])

def _tool(ctx):
    entry = ctx.attr.entry_point
    if not safe_relative_path(entry):
        fail("Tool entry_point must be a safe relative file path")
    directory = ctx.attr.layout[MSBuildLayoutInfo].directory
    files = depset([directory])
    tool = struct(directory = directory, entry_point = entry, files = files)
    return [DefaultInfo(files = files), MSBuildBindingInfo(tool = tool, property_name = ctx.attr.property_name)]

msbuild_tool = rule(
    implementation = _tool,
    attrs = {
        "layout": attr.label(mandatory = True, providers = [MSBuildLayoutInfo], cfg = "exec"),
        "entry_point": attr.string(mandatory = True),
        "property_name": attr.string(mandatory = True, doc = "MSBuild property name bound to this tool's entry point."),
    },
)
