"""Build a worker layer from a list of Debian package tars."""

load("@rules_distroless//distroless:defs.bzl", "flatten")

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

def worker_layer(name, tars):
    """Flatten package tars, preserving their order, then remove unused files.

    Args:
        name: Output layer target.
        tars: Ordered package archives for this layer.
    """
    flatten(
        name = name + "_untrimmed",
        deduplicate = True,
        tags = ["manual"],
        tars = tars,
    )
    _trim_layer(
        name = name,
        src = ":" + name + "_untrimmed",
        tags = ["manual"],
    )
