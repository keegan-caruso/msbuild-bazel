"""Shared native compiler settings and prepared VMR archives."""

NATIVE_ENV = {
    "LANG": "C.UTF-8",
    "PATH": "/usr/lib/llvm-22/bin:/usr/bin:/bin",
    "SOURCE_DATE_EPOCH": "315532800",
    "ZERO_AR_DATE": "1",
    "EXTRA_LDFLAGS": "-Wl,--build-id=sha1",
    "TZ": "UTC",
}
OFFLINE = {"block-network": "1"}

def runtime_sources(prepare):
    """Select native inputs from either a full or split VMR.

    Args:
        prepare: Target providing the verified source archives.

    Returns:
        The common archive, the archive with runtime sources and their unique action inputs.
    """
    groups = prepare[OutputGroupInfo]
    common = groups.sources.to_list()
    parts = [f for f in groups.component_sources.to_list() if f.basename == "runtime.tar"]
    if len(common) != 1 or len(parts) > 1:
        fail("Expected VMR sources and at most one runtime component")
    return struct(common = common[0], runtime = (parts or common)[0], inputs = common + parts)
