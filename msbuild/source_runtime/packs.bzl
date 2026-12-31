"""Build .NET 11 Linux developer packs from the declared runtime graph."""

load("//msbuild:defs.bzl", "MSBuildLayoutInfo", "msbuild_graph", "msbuild_graph_layout", "msbuild_layout")
load("//msbuild:graph.bzl", "MSBuildGraphInfo")
load("//msbuild:sdk.bzl", "msbuild_sdk")
load("//msbuild/private:defaults.bzl", "DOTNET_ISOLATED_ENV")
load("//msbuild/private:graph_artifacts.bzl", "require_output_layout")
load("//msbuild/private:native_tools.bzl", "NATIVE_TOOLS", "controller_action", "controller_attrs")
load("//msbuild/private:sdk_layout_files.bzl", "MSBuildSdkLayoutInfo", "sdk_layout_info")
load("//msbuild/private:sdk_repositories.bzl", "SDK_PLATFORMS")
load(":bootstrap.bzl", "bootstrap_product")

_TOOLCHAIN = Label("//msbuild:toolchain_type")

def _apphost_path(rid):
    return "11.0.1/runtimes/%s/native/apphost" % rid

def _pack(ctx):
    sdk = ctx.toolchains[_TOOLCHAIN]
    driver = ctx.attr.driver[MSBuildLayoutInfo].directory
    output = ctx.actions.declare_directory(ctx.label.name)
    source = ctx.attr.graph[MSBuildGraphInfo].directory if ctx.attr.graph else ctx.attr.layout[MSBuildLayoutInfo].directory
    metadata = [ctx.file.manifest] if ctx.attr.graph else []
    if ctx.attr.graph:
        require_output_layout(ctx.attr.graph[MSBuildGraphInfo].artifacts, "", directory = True)
        if source == None:
            fail("Source runtime packs require a complete graph workspace")
        selection = ctx.actions.declare_file(ctx.label.name + ".json")
        ctx.actions.write(selection, json.encode(ctx.attr.graph[MSBuildGraphInfo].projects))
        metadata.insert(0, selection)
    ctx.actions.run(
        executable = sdk.dotnet,
        inputs = [source] + metadata,
        toolchain = _TOOLCHAIN,
        tools = depset([driver], transitive = [sdk.runtime]),
        env = DOTNET_ISOLATED_ENV,
        execution_requirements = {"block-network": "1"},
        outputs = [output],
        arguments = [driver.path + "/Packs.dll", ctx.attr.kind, output.path, source.path] + ([ctx.attr.rid] if ctx.attr.kind == "runtime" else [f.path for f in metadata]),
        mnemonic = "SourceRuntimePack",
    )
    return [DefaultInfo(files = depset([output])), MSBuildLayoutInfo(directory = output)]

_build_pack = rule(
    implementation = _pack,
    attrs = {
        "kind": attr.string(mandatory = True, values = ["ref", "runtime", "aspnet"]),
        "rid": attr.string(),
        "driver": attr.label(providers = [MSBuildLayoutInfo], cfg = "exec", mandatory = True),
        "graph": attr.label(providers = [MSBuildGraphInfo]),
        "layout": attr.label(providers = [MSBuildLayoutInfo]),
        "manifest": attr.label(allow_single_file = True),
    },
    toolchains = [_TOOLCHAIN],
)

def _sdk_impl(ctx):
    # Keep the compiler and its own execution runtime intact. Only the three
    # source-built packs may supply the app's .NETCore.App framework assets.
    base = ctx.file.muxer.dirname or "."
    layout = ctx.attr.base[MSBuildSdkLayoutInfo] if MSBuildSdkLayoutInfo in ctx.attr.base else sdk_layout_info(ctx.file.muxer, ctx.files.base)
    if layout.dotnet != ctx.file.muxer:
        fail("SDK subsets must use the same dotnet executable")
    inputs = [layout.pack_compiler] + ([] if ctx.file.aspnet else [layout.aspnet_ref])
    root = ctx.label.name + "/"
    dotnet = ctx.actions.declare_file(root + "dotnet")
    dirs = [ctx.actions.declare_directory(root + directory) for directory in ["host", "shared", "sdk", "packs"]]

    # The standalone pack also exports its only member. Install it directly
    # here so the pack tree is only built when requested as a directory.
    pack = ctx.attr.apphost
    members = getattr(pack[MSBuildLayoutInfo], "static_files", {}) if MSBuildLayoutInfo in pack else {}
    member = _apphost_path(ctx.attr.rid)
    host = members.get(member) if len(members) == 1 else None
    packs = [ctx.file.references, ctx.file.runtime, host or ctx.file.apphost]
    if ctx.file.aspnet:
        packs.append(ctx.file.aspnet)
    controller_action(
        ctx,
        inputs = [ctx.file.muxer] + packs,
        transitive = inputs,
        outputs = [dotnet] + dirs,
        arguments = ["pack-sdk-layout", base, dotnet.dirname, member, "file" if host else "tree"] + [p.path for p in packs],
        mnemonic = "SourcePackSdkLayout",
    )
    return [DefaultInfo(files = depset([dotnet] + dirs)), OutputGroupInfo(dotnet = depset([dotnet])), sdk_layout_info(dotnet, [dotnet] + dirs)]

_sdk_layout = rule(
    implementation = _sdk_impl,
    toolchains = [NATIVE_TOOLS],
    attrs = controller_attrs() | {
        "rid": attr.string(mandatory = True, values = ["linux-arm64", "linux-x64"]),
        "base": attr.label(mandatory = True),
        "muxer": attr.label(allow_single_file = True, mandatory = True),
        "references": attr.label(allow_single_file = True, mandatory = True),
        "runtime": attr.label(allow_single_file = True, mandatory = True),
        "apphost": attr.label(allow_single_file = True, mandatory = True),
        "aspnet": attr.label(allow_single_file = True),
    },
)

def runtime_packs(name, bootstrap, prefix, rid, web = None):
    """Declare reference, runtime and apphost packs for the standalone product.

    Args:
        name: SDK toolchain prefix for consumers.
        bootstrap: Producer SDK toolchain.
        prefix: Runtime repository prefix.
        rid: Linux runtime identifier.
        web: Optional ASP.NET Core project graph repository prefix.
    """
    constraints = SDK_PLATFORMS[rid]
    msbuild_graph(
        name = "pack_driver_build",
        contract = Label(":packs/contract.json"),
        srcs = [],
        input_paths = {Label(":packs/" + file): file for file in ["Packs.csproj", "Program.cs"]},
        project_outputs = {"Packs.csproj|net11.0": ["bin/Release/net11.0", "Packs.dll", "Exe"]},
        target_compatible_with = constraints,
    )
    msbuild_graph_layout(
        name = "pack_driver",
        graph = ":pack_driver_build",
        project = "Packs.csproj",
    )
    common = dict(exec_compatible_with = constraints, target_compatible_with = constraints)
    _build_pack(
        name = "Microsoft.NETCore.App.Ref",
        kind = "ref",
        driver = ":pack_driver",
        graph = ":graph",
        manifest = native.package_relative_label("src/installer/pkg/sfx/Microsoft.NETCore.App/PackageOverrides.txt"),
        **common,
    )
    _build_pack(
        name = "Microsoft.NETCore.App.Runtime." + rid,
        kind = "runtime",
        rid = rid,
        driver = ":pack_driver",
        layout = ":product_layout",
        **common,
    )
    msbuild_layout(
        name = "Microsoft.NETCore.App.Host." + rid,
        paths = {native.package_relative_label("@" + prefix + "_native//:host_apphost"): _apphost_path(rid)},
        **common,
    )
    for target, pack in {
        "targeting_packs": "Microsoft.NETCore.App.Ref",
        "runtime_packs": "Microsoft.NETCore.App.Runtime." + rid,
        "apphost_packs": "Microsoft.NETCore.App.Host." + rid,
    }.items():
        bootstrap_product(name = target, actual = ":" + pack, bootstrap = bootstrap)

    if web:
        _build_pack(
            name = "Microsoft.AspNetCore.App.Ref",
            kind = "aspnet",
            driver = ":pack_driver",
            graph = native.package_relative_label(web + "graph"),
            manifest = Label(":11.0.1/aspnet/projects.json"),
            **common,
        )
        bootstrap_product(name = "aspnet_targeting_pack", actual = ":Microsoft.AspNetCore.App.Ref", bootstrap = bootstrap)
    runtime_pack_sdk(
        name = name,
        runtime_identifier = rid,
        base = Label(bootstrap).same_package_label("files"),
        muxer = Label(bootstrap).same_package_label("sdk/dotnet"),
        references = ":targeting_packs",
        runtime = ":runtime_packs",
        apphost = ":apphost_packs",
        aspnet = ":aspnet_targeting_pack" if web else None,
    )

def runtime_pack_sdk(name, base, muxer, references, runtime, apphost, aspnet = None, application_runtime = None, controller = None, runtime_identifier = "linux-arm64"):
    """Compose a Linux .NET 11 compiler with standalone application packs.

    Args:
        name: Prefix for the SDK toolchains.
        base: SDK files or trees rooted beside the muxer.
        controller: Bootstrap SDK implementation. Defaults to sdk_toolchain beside base.
        muxer: The compiler's dotnet executable.
        references: Standalone Microsoft.NETCore.App.Ref tree.
        runtime: Standalone Microsoft.NETCore.App.Runtime pack.
        runtime_identifier: Linux runtime identifier for the SDK and packs.
        apphost: Standalone Microsoft.NETCore.App.Host pack.
        application_runtime: Optional declared runtime for application execution.
        aspnet: Optional standalone ASP.NET reference pack.
    """
    constraints = SDK_PLATFORMS[runtime_identifier]
    _sdk_layout(
        name = name + "_layout",
        rid = runtime_identifier,
        base = base,
        controller = controller or native.package_relative_label(base).same_package_label("sdk_toolchain"),
        muxer = muxer,
        references = references,
        runtime = runtime,
        apphost = apphost,
        aspnet = aspnet,
        exec_compatible_with = constraints,
        target_compatible_with = constraints,
    )
    native.filegroup(name = name + "_dotnet", srcs = [":" + name + "_layout"], output_group = "dotnet")
    msbuild_sdk(
        name = name,
        dotnet = ":" + name + "_dotnet",
        files = [":" + name + "_layout"],
        sdk_version = "11.0.101",
        runtime_version = "11.0.1",
        runtime_identifier = runtime_identifier,
        frameworks = ["Microsoft.NETCore.App", "Microsoft.AspNetCore.App"],
        share_native_runtime = application_runtime != None,
        application_runtime = application_runtime,
    )
