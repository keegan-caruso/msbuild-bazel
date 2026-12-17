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
