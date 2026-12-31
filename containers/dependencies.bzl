"""Bazelisk for Linux developer images."""

load("@bazel_tools//tools/build_defs/repo:http.bzl", "http_file")

def _images(ctx):
    bazelisk = json.decode(ctx.read(Label("//:scripts/toolchains.json")))["bazelisk"]
    for arch, pin in {"amd64": bazelisk, "arm64": bazelisk["platforms"]["linux-arm64"]}.items():
        http_file(
            name = "container_bazelisk_" + arch,
            downloaded_file_path = "bazelisk",
            executable = True,
            sha256 = pin["sha256"],
            urls = [pin["url"]],
        )
    return ctx.extension_metadata(reproducible = True)

images = module_extension(implementation = _images)
