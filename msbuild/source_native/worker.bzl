"""Debian image platforms and execution constraints for pinned workers."""

load("@platforms_contrib//os/linux/libc/glibc:glibc.bzl", "glibc_version_constraints")
load("//msbuild/private:sdk_repositories.bzl", "sdk_constraint_names")

DEBIAN_ARCHES = {"linux-arm64": "arm64", "linux-x64": "amd64"}
DEBIAN_GLIBC = "2.41"

# Each image includes all capabilities of the preceding tiers.
WORKER_TIERS = ["managed_graph", "managed_test", "native_runtime", "source_build"]

def debian_constraints(rid):
    """Return the OS, CPU and available glibc versions for a Debian image."""
    if rid not in DEBIAN_ARCHES:
        fail("Unsupported Debian worker RID: " + rid)
    return sdk_constraint_names(rid) + [str(label) for label in glibc_version_constraints(DEBIAN_GLIBC)]

def worker_constraints(tier, rid):
    """Require a compatible Debian worker with at least the requested tools.

    Args:
        tier: Minimum worker image tier.
        rid: Linux runtime identifier.

    Returns:
        Canonical constraint labels, usable from generated repositories.
    """
    return debian_constraints(rid) + [
        str(Label("//msbuild:debian13_" + capability))
        for capability in WORKER_TIERS[:WORKER_TIERS.index(tier) + 1]
    ]

def _worker_lock(ctx):
    digest = ctx.read(Label("//msbuild:debian-trixie.sha256")).strip()
    if len(digest) != 64 or digest.strip("0123456789abcdef"):
        fail("Expected a SHA-256 pin for the Debian worker")
    ctx.file("BUILD.bazel", "")
    ctx.file("lock.bzl", "LOCK_SHA256 = %s\n" % repr(digest))

worker_lock = repository_rule(implementation = _worker_lock)
