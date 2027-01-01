"""Common Debian image platforms for managed and source workers."""

load("@platforms_contrib//os/linux/libc/glibc:glibc.bzl", "glibc_version_constraints")
load("//msbuild/private:sdk_repositories.bzl", "sdk_constraint_names")

DEBIAN_ARCHES = {"linux-arm64": "arm64", "linux-x64": "amd64"}
DEBIAN_GLIBC = "2.41"

def debian_constraints(rid):
    """Return the OS, CPU and available glibc versions for a Debian image."""
    if rid not in DEBIAN_ARCHES:
        fail("Unsupported Debian worker RID: " + rid)
    return sdk_constraint_names(rid) + [str(label) for label in glibc_version_constraints(DEBIAN_GLIBC)]
