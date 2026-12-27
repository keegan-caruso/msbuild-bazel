"""Expose the execution SDK host for the published app without requesting another SDK build."""

load("@rules_msbuild//msbuild:graph.bzl", "MSBuildGraphInfo")

def _publish_host(ctx):
    graph = ctx.attr.graph[MSBuildGraphInfo]
    host = ctx.actions.declare_file(ctx.label.name)
    ctx.actions.symlink(output = host, target_file = graph.dotnet)
    return [DefaultInfo(files = depset([host], transitive = [graph.sdk]))]

publish_host = rule(
    implementation = _publish_host,
    attrs = {"graph": attr.label(providers = [MSBuildGraphInfo], mandatory = True)},
)
