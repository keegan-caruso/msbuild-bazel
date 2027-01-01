"""Share the compiler pin between the image inventory and its LLVM layer."""

def _llvm_pin(ctx):
    ctx.file("BUILD.bazel", "")
    ctx.file("version.bzl", "LLVM_VERSION = %s\n" % repr(ctx.attr.version))

llvm_pin = repository_rule(
    implementation = _llvm_pin,
    attrs = {"version": attr.string(mandatory = True)},
)
