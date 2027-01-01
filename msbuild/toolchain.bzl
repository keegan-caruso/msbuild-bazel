"""Explicit MSBuild execution toolchain."""

load("//msbuild/private:product.bzl", "product", "product_attrs")
load("//msbuild/private:sdk_components.bzl", "sdk_components_attr", "sdk_components_for_target")

def _toolchain(ctx):
    sdk = sdk_components_for_target(ctx.executable.dotnet, ctx.attr.sdk, ctx.attr.sdk_version)
    identity = product(ctx, ctx.attr.runtime_version, ctx.attr.sdk_version)
    return [identity, platform_common.ToolchainInfo(
        product = identity,
        dotnet = ctx.executable.dotnet,
        runtime_identifier = ctx.attr.runtime_identifier,
        is_windows = ctx.attr.runtime_identifier.startswith("win-") if ctx.attr.runtime_identifier else ctx.executable.dotnet.extension == "exe",
        sdk = ctx.attr.sdk[DefaultInfo].files,
        # Compare the declared artifact set once classified, independently of
        # depset traversal order. Actual SDK bytes remain ordinary action inputs.
        sdk_identity = sdk.identity,
        runtime = sdk.runtime,
        components = sdk.parts,
        managed = sdk.managed,
        restore = sdk.restore,
        runner = ctx.file.runner,
        source_runner = ctx.file.source_runner,
        source_runner_support = ctx.attr.source_runner_support[DefaultInfo].files if ctx.attr.source_runner_support else depset(),
        runner_support = depset(transitive = [target[DefaultInfo].files for target in ctx.attr.runner_support]),
        sdk_version = ctx.attr.sdk_version,
        reuse_sdk_assemblies = ctx.attr.reuse_sdk_assemblies,
    )]

msbuild_toolchain = rule(
    implementation = _toolchain,
    attrs = product_attrs() | {
        "runtime_version": attr.string(),
        "dotnet": attr.label(executable = True, allow_single_file = True, cfg = "exec", mandatory = True),
        "sdk": sdk_components_attr(),
        "runner": attr.label(allow_single_file = True, mandatory = True, cfg = "exec"),
        "source_runner": attr.label(allow_single_file = True, cfg = "exec"),
        "source_runner_support": attr.label(cfg = "exec"),
        "runner_support": attr.label_list(allow_files = True, cfg = "exec"),
        "runtime_identifier": attr.string(),
        "reuse_sdk_assemblies": attr.bool(),
        "sdk_version": attr.string(default = "11.0.101"),
    },
)
