"""Developer images, loaders and tagged archives for Apple Container."""

load("@rules_img//img:image.bzl", "image_index", "image_manifest")
load("@rules_img//img:load.bzl", "image_load")
load("@rules_pkg//pkg:tar.bzl", "pkg_tar")

WORKER_ARCH = select({
    "@platforms//cpu:aarch64": "arm64",
    "@platforms//cpu:x86_64": "amd64",
})

def apple_container_tools():
    """Declare the shared Bazelisk layer."""
    pkg_tar(
        name = "bazelisk",
        srcs = select({
            "@platforms//cpu:aarch64": ["@container_bazelisk_arm64//file"],
            "@platforms//cpu:x86_64": ["@container_bazelisk_amd64//file"],
        }),
        mode = "0755",
        package_dir = "/usr/local/bin",
        visibility = ["//visibility:public"],
        tags = ["manual"],
    )

def apple_container_dev(name, base, tag, tars = []):
    """Add guest tools to a worker and expose a loader and tagged archive.

    Args:
        name: Public image target. The loader and archive add _load and _tar suffixes.
        base: Worker image label.
        tag: Image tag for the loader and archive.
        tars: Additional layers required by this variant.
    """
    image_manifest(
        name = name,
        base = base,
        env = {
            "RULES_MSBUILD_BAZELISK": "/usr/local/bin/bazelisk",
            "RULES_MSBUILD_CONTAINER_PREBUILT": "1",
            "RULES_MSBUILD_TAR": "/usr/bin/bsdtar",
        },
        tags = ["manual"],
        layers = tars + [
            "@debian_trixie//libarchive-tools:data",
            Label(":bazelisk"),
        ],
        visibility = ["//visibility:public"],
    )

    # Apple synthesizes different indexes for direct and archive imports of a
    # bare manifest. Supply the index so both paths pin the same digest.
    index = name.removesuffix("_dev") + "_index"
    image_index(
        name = index,
        manifests = [":" + name],
        tags = ["manual"],
    )
    image_load(
        name = name + "_load",
        daemon = "containerization",
        image = ":" + index,
        tag = "docker.io/library/" + tag,
        tags = ["manual"],
        visibility = ["//visibility:public"],
    )
    native.filegroup(
        name = name + "_tar",
        srcs = [":" + name + "_load"],
        output_group = "tarball",
        tags = ["manual"],
        visibility = ["//visibility:public"],
    )
