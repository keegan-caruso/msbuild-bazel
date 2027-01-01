"""Debian filesystem overlays for the graph and test layers."""

load("@rules_distroless//distroless:defs.bzl", "cacerts")
load("@rules_pkg//pkg:mappings.bzl", "pkg_files")
load("@rules_pkg//pkg:tar.bzl", "pkg_tar")

_MANAGED_DIRECTORIES = {
    "tmp": "1777",
    "root": "0700",
    "home/builder": "0755",
}

def configuration_tar(name, **kwargs):
    """Package worker configuration files and links with stable attributes."""

    # Links use 0777. Files keep the 0644 mode from pkg_files.
    pkg_tar(
        name = name,
        create_parents = False,
        mode = "0777",
        mtime = 0,
        portable_mtime = False,
        stamp = 0,
        tags = ["manual"],
        **kwargs,
    )

def worker_configuration(name = "configuration"):
    """Declare the configuration tars consumed by the worker images.

    Args:
        name: Suffix of the configuration tar target for each tier.
    """
    cacerts(
        name = "certificates",
        tags = ["manual"],
        package = "@debian_trixie//ca-certificates:data",
    )

    pkg_files(
        name = "accounts",
        srcs = [
            "etc/group",
            "etc/nsswitch.conf",
            "etc/passwd",
        ],
        prefix = "etc",
    )

    configuration_tar(
        name = "managed_" + name,
        srcs = [":accounts"],
        empty_dirs = _MANAGED_DIRECTORIES.keys(),
        modes = _MANAGED_DIRECTORIES,
        owners = {"home/builder": "1000.1000"},
        symlinks = {
            "etc/localtime": "../usr/share/zoneinfo/Etc/UTC",
        },
    )

    configuration_tar(
        name = "test_" + name,
        symlinks = {
            "usr/bin/sh": "bash",
            "usr/bin/awk": "mawk",
        },
    )
