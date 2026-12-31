"""Bazelisk for Linux ARM64 developer images."""

load("@bazel_tools//tools/build_defs/repo:http.bzl", "http_file")

def _images(ctx):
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
