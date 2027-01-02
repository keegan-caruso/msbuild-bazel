"""Precise source-declared SDK subsets for layout composition."""

visibility(["//msbuild", "//msbuild/testing"])

MSBuildSdkLayoutInfo = provider(
    "SDK layout subsets shared without enumerating the complete SDK.",
    fields = ["dotnet", "pack_compiler", "aspnet_ref", "runtime", "host_runtime", "runtime_roots"],
)

def sdk_prefix(dotnet):
    """Return the exec path prefix of the SDK, including a slash only for subdirectories."""
    return dotnet.dirname + "/" if dotnet.dirname not in ["", "."] else ""

def sdk_layout_info(dotnet, files):
    """Classify an explicitly supplied inventory at its producer.

    Args:
        dotnet: Muxer beside the SDK layout.
        files: Declared files or tree artifacts rooted beside dotnet.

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
            fail("SDK artifacts must be rooted beside dotnet: " + file.path)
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

def _files(targets):
    return depset(transitive = [target[DefaultInfo].files for target in targets])

def _file_layout(ctx):
    return [DefaultInfo(files = _files(ctx.attr.srcs)), sdk_layout_info(ctx.file.dotnet, ctx.files.srcs)]

# The public custom SDK boundary accepts ordinary files and filegroups.
sdk_file_layout = rule(
    implementation = _file_layout,
    attrs = {
        "dotnet": attr.label(allow_single_file = True, mandatory = True),
        "srcs": attr.label_list(allow_files = True, mandatory = True, allow_empty = False),
    },
)

def _declared_layout(ctx):
    # Downloaded repositories select these subsets with globs. Runtime and
    # pack consumers never have to enumerate the full SDK.
    return [DefaultInfo(files = _files(ctx.attr.srcs)), MSBuildSdkLayoutInfo(
        dotnet = ctx.file.dotnet,
        pack_compiler = _files(ctx.attr.pack_compiler),
        aspnet_ref = _files(ctx.attr.aspnet_ref),
        runtime = _files(ctx.attr.runtime),
        host_runtime = _files(ctx.attr.host_runtime),
        runtime_roots = {},
    )]

sdk_declared_layout = rule(
    implementation = _declared_layout,
    attrs = {
        "dotnet": attr.label(allow_single_file = True, mandatory = True),
        "srcs": attr.label_list(allow_files = True, mandatory = True, allow_empty = False),
        "pack_compiler": attr.label_list(allow_files = True),
        "aspnet_ref": attr.label_list(allow_files = True),
        "runtime": attr.label_list(allow_files = True),
        "host_runtime": attr.label_list(allow_files = True, mandatory = True, allow_empty = False),
    },
)

def _sdk_files(ctx):
    parts = [target[MSBuildSdkLayoutInfo] for target in ctx.attr.srcs]
    roots = {}
    for part in parts:
        if part.dotnet != ctx.file.dotnet:
            fail("SDK subsets must use the same dotnet executable")
        roots.update(part.runtime_roots)
    return [DefaultInfo(files = _files(ctx.attr.srcs)), MSBuildSdkLayoutInfo(
        dotnet = ctx.file.dotnet,
        pack_compiler = depset(transitive = [part.pack_compiler for part in parts]),
        aspnet_ref = depset(transitive = [part.aspnet_ref for part in parts]),
        runtime = depset(transitive = [part.runtime for part in parts]),
        host_runtime = depset(transitive = [part.host_runtime for part in parts]),
        runtime_roots = roots,
    )]

sdk_files = rule(
    implementation = _sdk_files,
    attrs = {
        "srcs": attr.label_list(providers = [MSBuildSdkLayoutInfo], mandatory = True, allow_empty = False),
        "dotnet": attr.label(allow_single_file = True, mandatory = True),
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
