"""Declared preparation for the pinned Debian 13 ARM64 native runtime producers."""

load("@rules_msbuild//msbuild:defs.bzl", "MSBuildLayoutInfo")
load("@rules_pkg//pkg:tar.bzl", "pkg_tar")

_TOOLCHAIN = "@rules_msbuild//msbuild:toolchain_type"

def _versions(ctx):
    tc = ctx.toolchains[_TOOLCHAIN]
    driver = ctx.attr.driver[MSBuildLayoutInfo].directory
    outputs = [ctx.actions.declare_file(ctx.label.name + "/" + name) for name in ["_version.h", "runtime_version.h", "_version.c"]]
    ctx.actions.run(
        executable = tc.dotnet,
        arguments = [driver.path + "/Task.dll", "versions", ctx.file.properties.path, ctx.file.header.path, ctx.file.runtime_header.path, ctx.file.implementation.path, ctx.attr.commit] + [file.path for file in outputs],
        inputs = depset([driver] + ctx.files.properties + ctx.files.header + ctx.files.runtime_header + ctx.files.implementation, transitive = [tc.runtime]),
        outputs = outputs,
        execution_requirements = {"block-network": "1"},
        mnemonic = "RuntimeNativeVersions",
    )
    return [DefaultInfo(files = depset(outputs)), OutputGroupInfo(header = depset([outputs[0]]), runtime_header = depset([outputs[1]]), implementation = depset([outputs[2]]))]

native_versions = rule(
    implementation = _versions,
    attrs = {
        "driver": attr.label(providers = [MSBuildLayoutInfo], cfg = "exec", mandatory = True),
        "properties": attr.label(allow_single_file = True, mandatory = True),
        "header": attr.label(allow_single_file = True, mandatory = True),
        "runtime_header": attr.label(allow_single_file = True, mandatory = True),
        "implementation": attr.label(allow_single_file = True, mandatory = True),
        "commit": attr.string(mandatory = True),
    },
    toolchains = [_TOOLCHAIN],
)

def native_inputs(name, commit):
    """Prepare versioned sources for the worker's native builds.

    Args:
        name: Source archive target name.
        commit: Pinned upstream source commit.
    """
    native_versions(
        name = "versions",
        driver = ":driver",
        properties = "@runtime_source//:eng/Versions.props",
        header = "@runtime_source//:eng/native/version/_version.h",
        runtime_header = "@runtime_source//:eng/native/version/runtime_version.h",
        implementation = "@runtime_source//:eng/native/version/_version.c",
        commit = commit,
    )
    for group in ["header", "runtime_header", "implementation"]:
        native.filegroup(name = group, srcs = [":versions"], output_group = group)
    pkg_tar(
        name = name,
        deps = ["@runtime_source//:native_sources"],
        mode = "0644",
        files = {":header": "artifacts/obj/_version.h", ":runtime_header": "artifacts/obj/runtime_version.h", ":implementation": "artifacts/obj/_version.c"},
        preserve_mode = False,
        mtime = 0,
        portable_mtime = False,
        stamp = 0,
    )
