"""Developer images and tagged OCI archives for Apple Container."""

load("@rules_distroless//distroless:defs.bzl", "flatten")
load("@rules_oci//oci:defs.bzl", "oci_image", "oci_image_index")
load("@rules_pkg//pkg:tar.bzl", "pkg_tar")
load("@rules_python//python:defs.bzl", "py_binary")

def apple_container_tools():
    """Declare the shared Bazelisk layer and OCI archive writer."""

    # OCI layers cannot use the Debian package's XZ compression.
    flatten(
        name = "bsdtar",
        tars = ["@worker_packages//:libarchive-tools"],
        tags = ["manual"],
    )
    pkg_tar(
        name = "bazelisk",
        srcs = ["@container_bazelisk//file"],
        mode = "0755",
        package_dir = "/usr/local/bin",
        tags = ["manual"],
    )

    py_binary(
        name = "oci_archive",
        srcs = ["oci_archive.py"],
        legacy_create_init = False,
    )

def apple_container_dev(name, base, tag, tars = []):
    """Add guest tools to a worker and expose its tagged archive.

    Args:
        name: Public image target. The archive target adds a _tar suffix.
        base: Worker image label.
        tag: Image tag embedded in the archive.
        tars: Additional layers required by this variant.
    """
    oci_image(
        name = name,
        base = base,
        env = {
            "RULES_MSBUILD_BAZELISK": "/usr/local/bin/bazelisk",
            "RULES_MSBUILD_CONTAINER_PREBUILT": "1",
            "RULES_MSBUILD_TAR": "/usr/bin/bsdtar",
        },
        tags = ["manual"],
        tars = tars + [
            ":bsdtar",
            ":bazelisk",
        ],
        visibility = ["//visibility:public"],
    )
    index = name.removesuffix("_dev") + "_index"
    oci_image_index(
        name = index,
        images = [":" + name],
        tags = ["manual"],
    )
    native.genrule(
        name = name + "_tar",
        srcs = [":" + index],
        outs = [name + ".tar"],
        cmd = "$(execpath :oci_archive) $(SRCS) %s $@" % tag,
        tags = ["manual"],
        tools = [":oci_archive"],
        visibility = ["//visibility:public"],
    )
