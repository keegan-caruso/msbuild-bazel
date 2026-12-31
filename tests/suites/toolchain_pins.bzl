"""Expose checkout pins to contributor tests and developer images."""

def _pins(ctx):
    ctx.file("BUILD.bazel", "")
    ctx.file("pins.bzl", """PINS = %s
LLVM_ARCHIVE = %s
SDK = %s
BAZEL = %s
EXPECTED_BAZEL = %s
""" % (
        repr(json.decode(ctx.read(ctx.attr.manifest))),
        repr(ctx.attr.llvm_archive),
        repr(json.decode(ctx.read(ctx.attr.global_json))["sdk"]["version"]),
        repr(native.bazel_version),
        repr(ctx.getenv("USE_BAZEL_VERSION") or ctx.read(ctx.attr.version_file).strip()),
    ))

toolchain_pins = repository_rule(
    implementation = _pins,
    # Refresh native.bazel_version when switching Bazel installations.
    local = True,
    attrs = {
        "llvm_archive": attr.string(mandatory = True),
        "manifest": attr.label(mandatory = True),
        "global_json": attr.label(mandatory = True),
        "version_file": attr.label(mandatory = True),
    },
)
