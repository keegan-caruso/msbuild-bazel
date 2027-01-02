"""Scope the producer SDK to a product and its transitive dependencies."""

load("@rules_msbuild//msbuild:defs.bzl", "MSBuildLayoutInfo", "MSBuildProductInfo")
load("@rules_msbuild//msbuild:graph.bzl", "MSBuildGraphInfo")

_EXTRA = "//command_line_option:extra_toolchains"

def _bootstrap_impl(settings, attr):
    # Later command-line registrations have higher priority in Bazel.
    # Keep unrelated toolchains and avoid growing the option on nested edges.
    other = [label for label in settings[_EXTRA] if label != attr.bootstrap]
    return {_EXTRA: other + [attr.bootstrap]}

producer_transition = transition(
    implementation = _bootstrap_impl,
    inputs = [_EXTRA],
    outputs = [_EXTRA],
)

def _product_impl(ctx):
    actual = ctx.attr.actual[0]
    result = [DefaultInfo(files = actual[DefaultInfo].files)]
    for info in [MSBuildLayoutInfo, MSBuildGraphInfo, MSBuildProductInfo]:
        if info in actual:
            result.append(actual[info])
    return result

bootstrap_product = rule(
    doc = "Build a source product with the pinned producer SDK in its own configuration.",
    implementation = _product_impl,
    attrs = {
        "bootstrap": attr.string(mandatory = True),
        "actual": attr.label(cfg = producer_transition, mandatory = True),
        "_allowlist_function_transition": attr.label(default = Label("@bazel_tools//tools/allowlists/function_transition_allowlist")),
    },
)
