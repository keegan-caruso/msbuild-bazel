"""Select Linux ARM64 image inputs independent of the Bazel host platform."""

load("@bazel_tools//tools/build_defs/repo:http.bzl", "http_file")

def _packages(ctx):
    ctx.file("BUILD.bazel", "")
    ctx.file("packages.bzl", "PACKAGES = %s\n" % repr(ctx.attr.names))

_packages_repo = repository_rule(
    implementation = _packages,
    attrs = {"names": attr.string_list()},
)

def _images(ctx):
    lock = json.decode(ctx.read(Label("//containers:debian-trixie.lock.json")))
    _packages_repo(
        name = "worker_packages",
        names = sorted([p["name"] for p in lock["packages"]]),
    )
    pin = json.decode(ctx.read(Label("//:scripts/toolchains.json")))["bazelisk"]["platforms"]["linux-arm64"]
    http_file(
        name = "container_bazelisk",
        downloaded_file_path = "bazelisk",
        executable = True,
        sha256 = pin["sha256"],
        urls = [pin["url"]],
    )
    return ctx.extension_metadata(reproducible = True)

images = module_extension(implementation = _images)
