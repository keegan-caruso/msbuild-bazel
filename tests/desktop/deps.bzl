"""Verified archives for the opt-in Windows desktop controls."""

load("@bazel_tools//tools/build_defs/repo:http.bzl", "http_file")
load("//msbuild/testing:internal.bzl", "sdk_archive")

SDK = "11.0.100-rc.1.26425.128"
WPF_TOOLS = {
    "strawberry-perl": ("5.38.0.1", "ca6402a466939d5d658cc0d09a20dc59635ae68f6903a92a747a802539e40908"),
    "net-framework-48-ref-assemblies": ("0.0.0.1", "1f5e9a77d8de4acef59c11145117e53d8e7943682cf95ac933e5ef4fbc311b0c"),
    "windows-sdk-d3d-redist": ("1.0.0", "a818a70f9e29d020f5ef6a5cda42a557cc8912ff44a8b781dd07866c1f1130cb"),
}

def _inputs(ctx):
    sdk_archive(
        name = "desktop_sdk",
        platform = "win-x64",
        version = SDK,
        runtime_version = "11.0.0-rc.1.26425.128",
        urls = ["https://builds.dotnet.microsoft.com/dotnet/Sdk/%s/dotnet-sdk-%s-win-x64.zip" % (SDK, SDK)],
        integrity = "sha512-w+7RZIdK3FJMNjRfdLDYZVIPRCeMHkKdrqW1S5TTi7jzhrddrraJoNa/heoH95WciZnrxeHpXywWZQVGiYI8Lw==",
    )
    for tool, (version, digest) in WPF_TOOLS.items():
        http_file(
            name = tool.replace("-", "_"),
            urls = ["https://netcorenativeassets.blob.core.windows.net/resource-packages/external/windows/{0}/{0}-{1}-win64-x64.zip".format(tool, version)],
            sha256 = digest,
            canonical_id = digest,
        )
    return ctx.extension_metadata(reproducible = True)

desktop_inputs = module_extension(implementation = _inputs)
