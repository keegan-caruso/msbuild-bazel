"""Debian image platforms and execution constraints for pinned workers."""

load("@rules_msbuild//msbuild:worker.bzl", _DEBIAN_ARCHES = "DEBIAN_ARCHES", _DEBIAN_GLIBC = "DEBIAN_GLIBC", _debian_constraints = "debian_constraints")

DEBIAN_ARCHES = _DEBIAN_ARCHES
DEBIAN_GLIBC = _DEBIAN_GLIBC
debian_constraints = _debian_constraints

# Each image includes all capabilities of the preceding tiers.
_CAPABILITIES = {
    "managed_graph": Label("@rules_msbuild//msbuild:debian13_managed_graph"),
    "managed_test": Label("@rules_msbuild//msbuild:debian13_managed_test"),
    "native_runtime": Label(":debian13_native_runtime"),
    "source_build": Label(":debian13_source_build"),
}
WORKER_TIERS = _CAPABILITIES.keys()

def worker_constraints(tier, rid):
    """Require a compatible Debian worker with at least the requested tools.

    Args:
        tier: Minimum worker image tier.
        rid: Linux runtime identifier.

    Returns:
        Canonical constraint labels, usable from generated repositories.
    """
    return debian_constraints(rid) + [
        str(_CAPABILITIES[capability])
        for capability in WORKER_TIERS[:WORKER_TIERS.index(tier) + 1]
    ]
