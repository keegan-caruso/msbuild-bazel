"""Pinned Linux SDK and runtime producers, separate from downloaded SDK selection."""

load("@rules_msbuild//msbuild:extension_api.bzl", "reserve_repository", "sdk_toolchain_hub")
load("//msbuild/source_runtime:developer_sdk.bzl", "developer_sdk", "standalone_source", "validate_source_sdk")
load("//msbuild/source_runtime:repositories.bzl", "standalone_repositories")
load(":repositories.bzl", "source_repositories")

_HUB = "dotnet_source_toolchains"

def _platforms(tag):
    return ["linux-arm64"] if tag.platforms == ["auto"] else tag.platforms

def _source(ctx):
    for mod in ctx.modules:
        for sdk in mod.tags.sdk:
            validate_source_sdk(sdk)
        for runtime in mod.tags.runtime:
            if runtime.metadata_urls:
                fail("Source runtimes use pinned inputs. Remove metadata_urls or use the downloaded runtime.")

    names = {_HUB: True}
    toolchains = {}
    for mod in ctx.modules:
        for sdk in mod.tags.sdk:
            reserve_repository(names, sdk.name)
            platforms = _platforms(sdk)
            developer_sdk(ctx, sdk, platforms, names)
            if sdk.register:
                toolchains[sdk.name] = platforms
        for runtime in mod.tags.runtime:
            reserve_repository(names, runtime.name)
            tag = struct(name = runtime.name, version = runtime.version, platforms = _platforms(runtime), kind = runtime.kind)
            if standalone_source(tag, True):
                standalone_repositories(ctx, tag, names)
            else:
                source_repositories(tag, True, names)

    # Preserve root-first declaration order. Runtime-only products supply
    # explicit application runtime labels and never register a compiler.
    sdk_toolchain_hub(name = _HUB, sdks = toolchains, direct = toolchains.keys())
    return ctx.extension_metadata(reproducible = True)

_sdk = tag_class(attrs = {
    "name": attr.string(default = "dotnet"),
    "version": attr.string(),
    "global_json": attr.label(),
    "register": attr.bool(default = True),
    "platforms": attr.string_list(default = ["auto"]),
    "source": attr.bool(default = True),
    "components": attr.bool(),
    "split_fsharp": attr.bool(),
    "runtime": attr.string(default = "bundled", values = ["bundled", "standalone"]),
    # Reject download overrides explicitly instead of silently ignoring pins.
    "releases_json": attr.label(),
    "metadata_urls": attr.string_list(),
})

_runtime = tag_class(attrs = {
    "name": attr.string(mandatory = True),
    "version": attr.string(mandatory = True),
    "kind": attr.string(values = ["", "coreclr", "aspnetcore", "aspnetcore-standalone"]),
    "platforms": attr.string_list(default = ["auto"]),
    "metadata_urls": attr.string_list(),
})

dotnet_source = module_extension(
    implementation = _source,
    tag_classes = {"sdk": _sdk, "runtime": _runtime},
)
