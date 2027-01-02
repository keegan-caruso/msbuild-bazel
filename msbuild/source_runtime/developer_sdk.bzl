"""Developer SDK selection and standalone runtime pack composition."""

load("@rules_msbuild//msbuild:extension_api.bzl", "global_json_sdk", "reserve_repository")
load("//msbuild/source_sdk:repositories.bzl", "source_doctor", "source_repositories")
load(":repositories.bzl", "standalone_repositories")

def validate_source_sdk(sdk):
    """Check a dotnet_source.sdk declaration before reading any inputs.

    Args:
        sdk: Source SDK tag.
    """
    if bool(sdk.version) == bool(sdk.global_json):
        fail("Specify exactly one of sdk.version or sdk.global_json")
    if not sdk.source and (sdk.components or sdk.split_fsharp):
        fail("components and split_fsharp require source = True")
    if sdk.split_fsharp and not sdk.components:
        fail("split_fsharp requires components = True")
    if not sdk.source and sdk.runtime != "standalone":
        fail('source = False requires runtime = "standalone". Use dotnet.sdk for downloaded SDKs.')
    if sdk.releases_json:
        fail("releases_json cannot be combined with source builds or standalone packs")
    if sdk.metadata_urls:
        fail("Source builds use pinned inputs. Remove metadata_urls or use the downloaded SDK.")

def standalone_source(tag, runtime_only):
    """Validate a source tag before declaring its repositories.

    Args:
        tag: A pinned SDK or runtime declaration.
        runtime_only: Whether this selects only a runtime.

    Returns:
        True for a standalone runtime and False for the VMR.
    """
    valid_platform = tag.platforms in [["linux-arm64"], ["linux-x64"]]
    if runtime_only and (tag.kind in ["coreclr", "aspnetcore-standalone"] or (not tag.kind and tag.version == "10.0.16")):
        if tag.version not in ["10.0.16", "11.0.1"] or not valid_platform:
            fail("dotnet_source.runtime supports only 10.0.16 and 11.0.1 for standalone linux-arm64 or linux-x64")
        if tag.kind == "aspnetcore-standalone" and tag.version != "11.0.1":
            fail("Standalone ASP.NET Core requires 11.0.1")
        return True
    version = "11.0.1" if runtime_only else "11.0.101"
    kind = "runtime" if runtime_only else "sdk"
    if tag.version != version or not valid_platform:
        fail('dotnet_source.%s supports only version %s with platforms = ["linux-arm64"] or ["linux-x64"]' % (kind, version))
    return False

def developer_sdk(ctx, sdk, platforms, names):
    """Compose a pinned SDK with the bundled or standalone runtime.

    Args:
        ctx: Module extension context.
        sdk: SDK declaration.
        platforms: Resolved target platforms.
        names: Repository names reserved by the dotnet_source extension.
    """
    standalone = sdk.runtime == "standalone"
    compiler = sdk.name + "_compiler" if standalone else sdk.name
    source = struct(
        name = compiler,
        version = global_json_sdk(ctx.read(sdk.global_json))["version"] if sdk.global_json else sdk.version,
        platforms = platforms,
        components = sdk.components,
        split_fsharp = sdk.split_fsharp,
    )
    standalone_source(source, False)
    if sdk.source:
        if standalone:
            reserve_repository(names, compiler)
        source_repositories(source, False, names)
    if standalone:
        runtime = sdk.name + "_standalone"
        reserve_repository(names, runtime)
        standalone_repositories(ctx, struct(name = runtime, version = "11.0.1", platforms = source.platforms, kind = "coreclr"), names)
        _pack_selection(name = sdk.name, rid = source.platforms[0], runtime = runtime, compiler = compiler if sdk.source else runtime + "_bootstrap", source = sdk.source, components = sdk.components)

def _pack_selection_impl(ctx):
    runtime = "@" + ctx.attr.runtime + "//:"
    compiler = "@" + ctx.attr.compiler + "//:"
    selection = "components" if ctx.attr.components else ("source" if ctx.attr.source else "downloaded")
    doctor = source_doctor(ctx, "11.0.1 standalone", ctx.attr.rid, selection + "-standalone")
    ctx.file("BUILD.bazel", doctor + """load(%s, "runtime_pack_sdk")
package(default_visibility = ["//visibility:public"])
sh_binary(name = "doctor", srcs = ["doctor.sh"])
runtime_pack_sdk(
    name = "sdk",
    runtime_identifier = %s,
    base = %s,
    muxer = %s,
    references = %s,
    runtime = %s,
    apphost = %s,
    application_runtime = %s,
)
alias(name = "runtime", actual = %s)
alias(name = "files", actual = ":sdk_files")
alias(name = "dotnet", actual = ":sdk_dotnet")
alias(name = "layout", actual = ":sdk_layout")
""" % (
        json.encode(str(ctx.attr._packs)),
        json.encode(ctx.attr.rid),
        json.encode(compiler + ("layout" if ctx.attr.source else "files")),
        json.encode(compiler + ("dotnet" if ctx.attr.source else "sdk/dotnet")),
        json.encode(runtime + "targeting_packs"),
        json.encode(runtime + "runtime_packs"),
        json.encode(runtime + "apphost_packs"),
        json.encode(runtime + "runtime"),
        json.encode(runtime + "runtime"),
    ))
    return ctx.repo_metadata(reproducible = True)

_pack_selection = repository_rule(
    implementation = _pack_selection_impl,
    attrs = {
        "runtime": attr.string(mandatory = True),
        "compiler": attr.string(mandatory = True),
        "rid": attr.string(mandatory = True),
        "source": attr.bool(),
        "components": attr.bool(),
        "_packs": attr.label(default = Label(":packs.bzl")),
    },
)
