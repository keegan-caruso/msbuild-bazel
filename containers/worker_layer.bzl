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

def worker_packages(name = "packages"):
    """Flatten and trim each disjoint set of locked Debian packages.

    Args:
        name: Suffix of the package tar target for each tier.
    """
    previous = ["@debian_trixie//libarchive-tools:data"]
    for tier, packages in [
        ("managed", [
            "@debian_trixie//base-files:data",
            "@debian_trixie//libc-bin",
            "@debian_trixie//libcom-err2:data",
            "@debian_trixie//libgssapi-krb5-2:data",
            "@debian_trixie//libicu76:data",
            "@debian_trixie//libk5crypto3:data",
            "@debian_trixie//libkeyutils1:data",
            "@debian_trixie//libkrb5-3:data",
            "@debian_trixie//libkrb5support0:data",
            "@debian_trixie//libssl3t64:data",
            "@debian_trixie//libstdc++6:data",
            "@debian_trixie//libzstd1:data",
            "@debian_trixie//tzdata:data",
            "@debian_trixie//zlib1g:data",
        ]),
        ("test", [
            "@debian_trixie//bash",
            "@debian_trixie//coreutils",
            "@debian_trixie//findutils",
            "@debian_trixie//grep",
            "@debian_trixie//sed",
        ]),
        ("archive", [
            "@debian_trixie//libarchive-tools",
        ]),
        ("native", [
            "@debian_trixie//binutils",
            "@debian_trixie//cmake",
            "@debian_trixie//diffutils",
            "@debian_trixie//gzip",
            "@debian_trixie//libc6-dev",
            "@debian_trixie//libicu-dev",
            "@debian_trixie//libkrb5-dev",
            "@debian_trixie//liblttng-ust-dev",
            "@debian_trixie//libnuma-dev",
            "@debian_trixie//libssl-dev",
            "@debian_trixie//libstdc++-14-dev",
            "@debian_trixie//libunwind-dev",
            "@debian_trixie//libxml2",
            "@debian_trixie//ninja-build",
            "@debian_trixie//pkgconf",
            "@debian_trixie//python-is-python3",
            "@debian_trixie//tar",
            "@debian_trixie//xz-utils",
            "@debian_trixie//zlib1g-dev",
        ]),
        ("source", [
            "@debian_trixie//curl",
            "@debian_trixie//git",
            "@debian_trixie//gpg",
            "@debian_trixie//gpgv",
            "@debian_trixie//libbrotli-dev",
            "@debian_trixie//pigz",
        ]),
        ("debug", [
            "@debian_trixie//liblldb-22-dev",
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
