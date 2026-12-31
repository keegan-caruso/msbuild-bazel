"""Developer images and tagged OCI archives for Apple Container."""

load("@rules_oci//oci:defs.bzl", "oci_image", "oci_image_index")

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
            "@debian_trixie//libarchive-tools/arm64:data",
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
