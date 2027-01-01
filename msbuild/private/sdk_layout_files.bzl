"""Precise source-declared SDK subsets for layout composition."""

MSBuildSdkLayoutInfo = provider(
    "SDK layout subsets shared without enumerating the complete SDK.",
    fields = ["dotnet", "pack_compiler", "aspnet_ref", "runtime", "host_runtime", "runtime_roots"],
)

def sdk_prefix(dotnet):
    """Return the exec path prefix of the SDK, including a slash only for subdirectories."""
    return dotnet.dirname + "/" if dotnet.dirname not in ["", "."] else ""

def sdk_layout_info(dotnet, files):
    """Classify a producer's small declared inventory, or a legacy base label.

    Args:
        dotnet: Muxer beside the SDK layout.
        files: Local declared products, or a legacy untyped base inventory.

    Returns:
        SDK subset provider. An opaque packs tree remains a conservative input.
    """
    root = sdk_prefix(dotnet)
    compiler = []
    aspnet = []
    runtime = []
    host_runtime = []
    roots = {}
    runtime_names = [dotnet.basename, "host", "shared", "LICENSE.txt", "ThirdPartyNotices.txt"]
    for file in files:
        if root and not file.path.startswith(root):
            continue
        path = file.path[len(root):]
        top = path.split("/")[0]
        if file == dotnet or top in ["host", "shared", "sdk"]:
            compiler.append(file)
        if (file.is_directory and path == "packs") or path == "packs/Microsoft.AspNetCore.App.Ref" or path.startswith("packs/Microsoft.AspNetCore.App.Ref/"):
            aspnet.append(file)
        if file == dotnet or top in ["host", "shared"]:
            host_runtime.append(file)
        if file == dotnet or top in ["host", "shared"] or path in ["LICENSE.txt", "ThirdPartyNotices.txt"]:
            runtime.append(file)
        if path in runtime_names:
            roots[path] = file
    return MSBuildSdkLayoutInfo(dotnet = dotnet, pack_compiler = depset(compiler), aspnet_ref = depset(aspnet), runtime = depset(runtime), host_runtime = depset(host_runtime), runtime_roots = roots)

def _sdk_files(ctx):
    files = depset(transitive = [target[DefaultInfo].files for target in ctx.attr.srcs])
    result = [DefaultInfo(files = files)]
    dotnet = ctx.file.dotnet
    if ctx.attr.declared_subsets:
        # Downloaded repositories select these paths with globs. No consumer
        # needs to traverse the SDK's complete DefaultInfo file set.
        result.append(MSBuildSdkLayoutInfo(
            dotnet = dotnet,
            pack_compiler = depset(transitive = [target[DefaultInfo].files for target in ctx.attr.pack_compiler]),
            aspnet_ref = depset(transitive = [target[DefaultInfo].files for target in ctx.attr.aspnet_ref]),
            runtime = depset(transitive = [target[DefaultInfo].files for target in ctx.attr.runtime]),
            host_runtime = depset(transitive = [target[DefaultInfo].files for target in ctx.attr.host_runtime]) if ctx.attr.host_runtime else None,
            runtime_roots = {},
        ))
    elif ctx.attr.srcs and all([MSBuildSdkLayoutInfo in target for target in ctx.attr.srcs]):
        parts = [target[MSBuildSdkLayoutInfo] for target in ctx.attr.srcs]
        roots = {}
        for part in parts:
            if part.dotnet != dotnet:
                fail("SDK subsets must use the same dotnet executable")
            roots.update(part.runtime_roots)
        result.append(MSBuildSdkLayoutInfo(
            dotnet = dotnet,
            pack_compiler = depset(transitive = [part.pack_compiler for part in parts]),
            aspnet_ref = depset(transitive = [part.aspnet_ref for part in parts]),
            runtime = depset(transitive = [part.runtime for part in parts]),
            host_runtime = depset(transitive = [part.host_runtime for part in parts]) if all([part.host_runtime != None for part in parts]) else None,
            runtime_roots = roots,
        ))

    # Custom filegroups retain their original DefaultInfo contract. Only an
    # actual pack-layout consumer falls back to classifying an untyped label.
    return result

sdk_files = rule(
    implementation = _sdk_files,
    attrs = {
        "srcs": attr.label_list(allow_files = True),
        "dotnet": attr.label(allow_single_file = True, mandatory = True),
        "declared_subsets": attr.bool(),
        "pack_compiler": attr.label_list(allow_files = True),
        "aspnet_ref": attr.label_list(allow_files = True),
        "runtime": attr.label_list(allow_files = True),
        "host_runtime": attr.label_list(allow_files = True),
    },
)

def _apphost(ctx):
    return [platform_common.ToolchainInfo(
        template = ctx.file.template,
        runtime_identifier = ctx.attr.runtime_identifier,
        sdk_version = ctx.attr.sdk_version,
    )]

# Keep this independent of the runtime toolchain. A source-built runtime
# can itself depend on the MSBuild graph requesting a template.
sdk_apphost = rule(
    implementation = _apphost,
    attrs = {
        "template": attr.label(allow_single_file = True),
        "runtime_identifier": attr.string(mandatory = True),
        "sdk_version": attr.string(mandatory = True),
    },
)
