"""Build a worker layer from a list of Debian package tars."""

load("@rules_distroless//distroless:defs.bzl", "flatten")

# Container helpers share the repository's pinned source-tool bootstrap.
# buildifier: disable=bzl-visibility
load("//msbuild/private:source_tools.bzl", "controller_action")

# Resolve package closures with rules_distroless. Each archive belongs to
# the first layer that needs it, even when several roots depend on it.
def _difference(ctx):
    excluded = {file: True for file in ctx.files.exclude}
    return [DefaultInfo(files = depset([file for file in ctx.files.srcs if file not in excluded]))]

_layer_inputs = rule(
    implementation = _difference,
    attrs = {
        "srcs": attr.label_list(),
        "exclude": attr.label_list(),
    },
)

def _trim(ctx):
    output = ctx.actions.declare_file(ctx.label.name + ".tar")
    controller_action(
        ctx,
        arguments = ["trim-worker-layer", ctx.file.src.path, output.path],
        inputs = [ctx.file.src],
        outputs = [output],
        mnemonic = "TrimWorkerLayer",
    )
    return [DefaultInfo(files = depset([output]))]

_trim_layer = rule(
    implementation = _trim,
    attrs = {
        "src": attr.label(allow_single_file = True, mandatory = True),
        "controller": attr.label(default = "@test_dotnet//:sdk_toolchain", cfg = "exec", providers = [platform_common.ToolchainInfo]),
    },
)

def worker_packages(name, tiers, exclude = []):
    """Flatten and trim each disjoint set of locked Debian packages.

    Args:
        name: Suffix of the package tar target for each tier.
        tiers: Ordered pairs of layer name and package roots.
        exclude: Package input groups already present in the base image.
    """
    previous = ["@debian_trixie//libarchive-tools:data"] + exclude
    for tier, packages in tiers:
        layer = tier + "_" + name
        _layer_inputs(
            name = layer + "_inputs",
            srcs = packages,
            exclude = previous,
            tags = ["manual"],
            visibility = ["//visibility:public"],
        )
        previous = previous + [":" + layer + "_inputs"]
        flatten(
            name = layer + "_untrimmed",
            deduplicate = True,
            tags = ["manual"],
            tars = [":" + layer + "_inputs"],
        )
        _trim_layer(
            name = layer,
            src = ":" + layer + "_untrimmed",
            visibility = ["//visibility:public"],
            tags = ["manual"],
        )
