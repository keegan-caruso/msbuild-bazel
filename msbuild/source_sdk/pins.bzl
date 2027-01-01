"""Expose the worker digest and signed source versions to source rules."""

def _source_pins(ctx):
    digest = ctx.read(Label("//msbuild/source_native:debian-trixie.sha256")).strip()
    if len(digest) != 64 or digest.strip("0123456789abcdef"):
        fail("Expected a SHA-256 pin for the Debian worker")
    ctx.file("lock.bzl", "LOCK_SHA256 = %s\n" % repr(digest))

    pin = json.decode(ctx.read(Label(":pin-linux-11.json")))
    release = pin["releaseManifest"]
    scripts = ["system-native.sh", "native-smoke.sh"]
    ctx.file("BUILD.bazel", "exports_files(%s)" % repr(scripts))
    for name in scripts:
        ctx.template(name, Label(":" + name), {
            "@SDK_VERSION@": release["sdkVersion"],
            "@RUNTIME_VERSION@": release["runtimeVersion"],
            "@VMR_REVISION@": pin["sourceRevision"],
        })
    ctx.file("versions.bzl", """SDK_VERSION = %s
RUNTIME_VERSION = %s
VMR_REVISION = %s
""" % (repr(release["sdkVersion"]), repr(release["runtimeVersion"]), repr(pin["sourceRevision"])))

source_pins = repository_rule(implementation = _source_pins)
