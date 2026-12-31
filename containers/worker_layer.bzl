"""Build a worker layer from a list of Debian package tars."""

load("@rules_distroless//distroless:defs.bzl", "flatten")
load("@rules_python//python:defs.bzl", "py_binary")
load("@worker_packages//:packages.bzl", "LAYERS")

def _trim(ctx):
    output = ctx.actions.declare_file(ctx.label.name + ".tar")
    ctx.actions.run(
        executable = ctx.executable._filter,
        arguments = [ctx.file.src.path, output.path],
        inputs = [ctx.file.src],
        outputs = [output],
        mnemonic = "TrimWorkerLayer",
        toolchain = None,
    )
    return [DefaultInfo(files = depset([output]))]

_trim_layer = rule(
    implementation = _trim,
    attrs = {
        "src": attr.label(allow_single_file = True, mandatory = True),
        "_filter": attr.label(default = "//containers:worker_layer", cfg = "exec", executable = True),
    },
)

def worker_packages(name = "packages"):
    """Flatten and trim each disjoint set of locked Debian packages.

    Args:
        name: Suffix of the package tar target for each tier.
    """
    py_binary(
        name = "worker_layer",
        srcs = ["worker_layer.py"],
        legacy_create_init = False,
    )
    for tier, packages in LAYERS.items():
        layer = tier + "_" + name
        flatten(
            name = layer + "_untrimmed",
            deduplicate = True,
            tags = ["manual"],
            tars = ["@debian_trixie//%s/arm64:data" % package for package in packages],
        )
        _trim_layer(
            name = layer,
            src = ":" + layer + "_untrimmed",
            tags = ["manual"],
        )
