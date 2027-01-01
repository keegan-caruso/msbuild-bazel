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

VmrSourcesInfo = provider(
    "Source partitioning declared by the VMR preparation action.",
    fields = {"split_sources": "Whether the runtime is a separate component archive."},
)

def runtime_sources(prepare):
    """Select exactly the native inputs declared by the VMR producer.

    Args:
        prepare: Signature-verified source target providing VmrSourcesInfo.

    Returns:
        The common archive, the runtime source archive and their unique action inputs.
    """
    groups = prepare[OutputGroupInfo]
    split_sources = prepare[VmrSourcesInfo].split_sources
    common = groups.sources.to_list()
    components = groups.component_sources.to_list()
    if len(common) != 1:
        fail("Expected one common VMR source archive")
    if not split_sources:
        if components:
            fail("A full VMR preparation cannot provide component archives")
        return struct(common = common[0], runtime = common[0], inputs = common)
    runtime = [f for f in components if f.basename == "runtime.tar"]
    if len(runtime) != 1:
        fail("A split VMR preparation requires exactly one runtime.tar")
    return struct(common = common[0], runtime = runtime[0], inputs = common + runtime)
