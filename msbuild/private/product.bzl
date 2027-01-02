"""Common product identity, independent of the layout's storage representation."""

visibility(["//msbuild"])

MSBuildProductInfo = provider(
    "Declared SDK or runtime identity. None means that the producer made no claim.",
    fields = {
        "sdk_version": "SDK version string or None for a runtime-only product.",
        "runtime_identifier": "Platform string, possibly empty.",
        "runtime_version": "Runtime version string, possibly empty.",
        "frameworks": "List of declared shared framework names.",
        "source_revision": "Source revision or None. Runtime layouts forward the sourceCommit provenance value.",
        "integrity": "Archive integrity string or None.",
        "signed": "Signing claim, Boolean or None.",
        "ready_to_run": "ReadyToRun claim, Boolean or None.",
    },
)

def product_attrs():
    """Return optional identity attributes shared by compiler and runtime rules."""
    return {
        "frameworks": attr.string_list(),
        "source_revision": attr.string(),
        "integrity": attr.string(),
    }

def product(ctx, version, sdk_version = ""):
    """Construct a product identity from the producer's declared facts.

    Args:
        ctx: Rule context.
        version: Shared framework version.
        sdk_version: Compiler version for a complete SDK.

    Returns:
        An MSBuildProductInfo provider.
    """
    if ctx.attr.integrity and ctx.attr.source_revision:
        fail("Product identity must distinguish a downloaded archive from a source revision")
    frameworks = ctx.attr.frameworks
    if len(frameworks) != len({f: True for f in frameworks}):
        fail("Duplicate product framework")
    if frameworks and (not version or not ctx.attr.runtime_identifier):
        fail("Framework products require a version and runtime identifier")
    return MSBuildProductInfo(
        sdk_version = sdk_version or None,
        runtime_identifier = ctx.attr.runtime_identifier,
        runtime_version = version,
        frameworks = frameworks,
        source_revision = ctx.attr.source_revision or None,
        integrity = ctx.attr.integrity or None,
        signed = None,
        ready_to_run = None,
    )
