"""Expose the signed source pin to analysis without copying version literals."""

def _versions(ctx):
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

vmr_versions = repository_rule(implementation = _versions)
