"""Build a worker layer from a list of Debian package tars."""

load("@rules_distroless//distroless:defs.bzl", "flatten")
load("@rules_python//python:defs.bzl", "py_binary")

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
    previous = ["@debian_trixie//libarchive-tools/arm64:data"]
    for tier, packages in [
        ("managed", [
            "@debian_trixie//base-files/arm64:data",
            "@debian_trixie//libc-bin/arm64",
            "@debian_trixie//libcom-err2/arm64:data",
            "@debian_trixie//libgssapi-krb5-2/arm64:data",
            "@debian_trixie//libicu76/arm64:data",
            "@debian_trixie//libk5crypto3/arm64:data",
            "@debian_trixie//libkeyutils1/arm64:data",
            "@debian_trixie//libkrb5-3/arm64:data",
            "@debian_trixie//libkrb5support0/arm64:data",
            "@debian_trixie//libssl3t64/arm64:data",
            "@debian_trixie//libstdc++6/arm64:data",
            "@debian_trixie//libzstd1/arm64:data",
            "@debian_trixie//tzdata/arm64:data",
            "@debian_trixie//zlib1g/arm64:data",
        ]),
        ("test", [
            "@debian_trixie//bash/arm64",
            "@debian_trixie//coreutils/arm64",
            "@debian_trixie//findutils/arm64",
            "@debian_trixie//grep/arm64",
            "@debian_trixie//sed/arm64",
        ]),
        ("archive", [
            "@debian_trixie//libarchive-tools/arm64",
        ]),
        ("native", [
            "@debian_trixie//binutils/arm64",
            "@debian_trixie//cmake/arm64",
            "@debian_trixie//diffutils/arm64",
            "@debian_trixie//gzip/arm64",
            "@debian_trixie//libc6-dev/arm64",
            "@debian_trixie//libicu-dev/arm64",
            "@debian_trixie//libkrb5-dev/arm64",
            "@debian_trixie//liblttng-ust-dev/arm64",
            "@debian_trixie//libnuma-dev/arm64",
            "@debian_trixie//libssl-dev/arm64",
            "@debian_trixie//libstdc++-14-dev/arm64",
            "@debian_trixie//libunwind-dev/arm64",
            "@debian_trixie//libxml2/arm64",
            "@debian_trixie//ninja-build/arm64",
            "@debian_trixie//pkgconf/arm64",
            "@debian_trixie//python-is-python3/arm64",
            "@debian_trixie//tar/arm64",
            "@debian_trixie//xz-utils/arm64",
            "@debian_trixie//zlib1g-dev/arm64",
        ]),
        ("source", [
            "@debian_trixie//curl/arm64",
            "@debian_trixie//git/arm64",
            "@debian_trixie//gpg/arm64",
            "@debian_trixie//gpgv/arm64",
            "@debian_trixie//libbrotli-dev/arm64",
            "@debian_trixie//pigz/arm64",
        ]),
        ("debug", [
            "@debian_trixie//liblldb-22-dev/arm64",
        ]),
    ]:
        layer = tier + "_" + name
        _layer_inputs(
            name = layer + "_inputs",
            srcs = packages,
            exclude = previous,
            tags = ["manual"],
            visibility = ["//tests/analysis:__pkg__"],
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
            tags = ["manual"],
        )
