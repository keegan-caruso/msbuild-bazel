"""Assemble and bind a declared native compiler tree for MSBuild actions."""

load("//msbuild/private:artifact_tools.bzl", "artifact_action")
load(":paths.bzl", _TOOLCHAIN = "TOOLCHAIN")

def _native_toolchain_archive(ctx):
    root = ctx.actions.declare_directory(ctx.label.name + ".root")
    request = ctx.actions.declare_file(ctx.label.name + ".json")
    ctx.actions.write(request, json.encode({
        "archive": ctx.file.archive.path,
        "archiveSha256": ctx.attr.archive_sha256,
        "output": root.path,
    }))
    artifact_action(
        ctx,
        arguments = ["native-toolchain", request.path],
        inputs = [ctx.file.archive, request],
        outputs = [root],
        mnemonic = "MSBuildNativeToolchainExtract",
        env = {"LANG": "en_US.UTF-8"},
        execution_requirements = {"block-network": "1"},
    )
    return [DefaultInfo(files = depset([root]))]

msbuild_native_toolchain_archive = rule(
    implementation = _native_toolchain_archive,
    attrs = {
        "archive": attr.label(allow_single_file = [".tar.gz"], mandatory = True),
        "archive_sha256": attr.string(mandatory = True),
    },
    toolchains = [_TOOLCHAIN],
)

def _native_toolchain(ctx):
    if not ctx.file.root.is_directory:
        fail("Native toolchain root must be a single tree artifact")
    return [platform_common.ToolchainInfo(root = ctx.file.root)]

msbuild_native_toolchain = rule(
    implementation = _native_toolchain,
    attrs = {"root": attr.label(allow_single_file = True, cfg = "exec", mandatory = True)},
)
