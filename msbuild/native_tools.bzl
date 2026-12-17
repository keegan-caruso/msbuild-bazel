"""Optional prebuilt Native AOT tools for the execution platform."""

load("//msbuild/private:sdk_repositories.bzl", "SDK_PLATFORMS")

def _tools(ctx):
    return [platform_common.ToolchainInfo(rid = ctx.attr.rid, artifact_tools = ctx.file.artifact_tools, launcher = ctx.file.build_launcher)]

_tools_impl = rule(
    implementation = _tools,
    attrs = {
        "rid": attr.string(mandatory = True),
        "artifact_tools": attr.label(allow_single_file = True, mandatory = True, cfg = "exec"),
        "build_launcher": attr.label(allow_single_file = True, mandatory = True, cfg = "exec"),
    },
)

def msbuild_native_tools(name, runtime_identifier, artifact_tools, build_launcher):
    """Declare a toolchain for register_toolchains in MODULE.bazel.

    Args:
        name: Toolchain target name.
        runtime_identifier: Execution OS and CPU, e.g. osx-arm64.
        artifact_tools: Executable ArtifactTools file.
        build_launcher: Executable BuildLauncher file.
    """
    _tools_impl(name = name + "_impl", rid = runtime_identifier, artifact_tools = artifact_tools, build_launcher = build_launcher)
    native.toolchain(
        name = name,
        toolchain = ":" + name + "_impl",
        toolchain_type = Label("//msbuild:native_tools_type"),
        exec_compatible_with = [Label(value) for value in SDK_PLATFORMS[runtime_identifier]],
    )

def _native_tools_archive(ctx):
    rid = ctx.attr.runtime_identifier
    if not ctx.attr.sha256:
        fail("Native tools require a SHA-256 pin")
    ctx.download_and_extract(
        url = ctx.attr.urls,
        sha256 = ctx.attr.sha256,
        canonical_id = ctx.attr.sha256,
        type = "tar.gz",
    )
    if ctx.read("RID").strip() != rid:
        fail("Native tools archive does not match " + rid)
    suffix = ".exe" if rid.startswith("win-") else ""
    for tool in ["Tooling", "ArtifactTools", "BuildLauncher"]:
        if not ctx.path(tool + suffix).exists:
            fail("Native tools archive is missing " + tool + suffix)
    ctx.file("BUILD.bazel", """load(%s, "msbuild_native_tools")
package(default_visibility = ["//visibility:public"])
exports_files(["Tooling%s", "SHA256SUMS"])
msbuild_native_tools(
    name = "tools",
    runtime_identifier = %s,
    artifact_tools = "ArtifactTools%s",
    build_launcher = "BuildLauncher%s",
)
""" % (json.encode(str(ctx.attr._rules)), suffix, json.encode(rid), suffix, suffix))
    return ctx.repo_metadata(reproducible = True)

native_tools_archive = repository_rule(
    implementation = _native_tools_archive,
    attrs = {
        "runtime_identifier": attr.string(mandatory = True, values = SDK_PLATFORMS.keys()),
        "urls": attr.string_list(mandatory = True, allow_empty = False),
        "sha256": attr.string(mandatory = True),
        "_rules": attr.label(default = Label("//msbuild:native_tools.bzl")),
    },
)
