"""Precise pack compiler and runtime subsets for downloaded and tree SDKs."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild:defs.bzl", "MSBuildLayoutInfo", "msbuild_layout")
load("//msbuild/source_runtime:bootstrap.bzl", "bootstrap_product")
load("//msbuild/source_runtime:native_product.bzl", "runtime_native_sources")
load("//msbuild/source_runtime:packs.bzl", "runtime_pack_sdk")
load("//msbuild/source_sdk:producer.bzl", "source_runtime_layout")
load("//msbuild/testing:defs.bzl", "MSBuildSdkLayoutInfo", "sdk_files", "sdk_layout_info")
load(":helpers.bzl", "action", "paths")

_SDK_SUBSET_PLATFORM = {
    "//command_line_option:platforms": str(Label(":sdk_subset_linux")),
    "//command_line_option:extra_execution_platforms": [str(Label(":sdk_subset_linux"))],
}

def _fixture(ctx):
    root = ctx.label.name + "/"
    dotnet = ctx.actions.declare_file(root + "dotnet")
    ctx.actions.write(dotnet, "", is_executable = True)
    names = ["host", "shared", "sdk", "packs", "templates"] if ctx.attr.trees else [
        "host/fxr/core.so",
        "shared/Microsoft.NETCore.App/core.dll",
        "shared/Microsoft.AspNetCore.App/web.dll",
        "sdk/11.0.101/Roslyn/csc.dll",
        "packs/Microsoft.AspNetCore.App.Ref/ref.dll",
        "packs/Microsoft.NETCore.App.Ref/ref.dll",
        "templates/template.nupkg",
    ]
    files = [dotnet]
    for path in names:
        file = ctx.actions.declare_directory(root + path) if ctx.attr.trees else ctx.actions.declare_file(root + path)
        if ctx.attr.trees:
            ctx.actions.run_shell(outputs = [file], arguments = [file.path], command = 'mkdir -p "$1"')
        else:
            ctx.actions.write(file, "")
        files.append(file)
    for name in ["LICENSE.txt", "ThirdPartyNotices.txt"]:
        file = ctx.actions.declare_file(root + name)
        ctx.actions.write(file, "")
        files.append(file)
    info = sdk_layout_info(dotnet, files)
    unrelated = ctx.actions.declare_file(ctx.label.name + ".unrelated")
    ctx.actions.write(unrelated, "")
    result = [DefaultInfo(files = depset(files + [unrelated])), OutputGroupInfo(
        dotnet = depset([dotnet]),
        pack_compiler = info.pack_compiler,
        aspnet_ref = info.aspnet_ref,
        runtime = info.runtime,
    )]
    return result + ([info] if ctx.attr.trees else [])

_fixture_rule = rule(implementation = _fixture, attrs = {"trees": attr.bool()})

def _packs(ctx):
    files = [ctx.actions.declare_directory(ctx.label.name + "/" + name) for name in ["ref", "runtime", "apphost", "aspnet"]]
    for file in files:
        ctx.actions.run_shell(outputs = [file], arguments = [file.path], command = 'mkdir -p "$1"')
    return [DefaultInfo(files = depset(files)), OutputGroupInfo(**{name: depset([file]) for name, file in zip(["ref", "runtime", "apphost", "aspnet"], files)})]

_packs_rule = rule(implementation = _packs)

def _subsets(env, targets, tree, replaced):
    base = "tests/analysis/sdk_subset_" + ("source" if tree else "downloaded") + "_input/"
    compiler = ["dotnet", "host", "shared", "sdk"] if tree else ["dotnet", "host/fxr/core.so", "shared/Microsoft.NETCore.App/core.dll", "shared/Microsoft.AspNetCore.App/web.dll", "sdk/11.0.101/Roslyn/csc.dll"]
    aspnet = ["packs"] if tree else ["packs/Microsoft.AspNetCore.App.Ref/ref.dll"]
    expected = [base + path for path in compiler + ([] if replaced else aspnet)]
    packs = "tests/analysis/sdk_subset_packs/"
    expected += [packs + name for name in ["ref", "runtime", "apphost"] + (["aspnet"] if replaced else [])]
    build = action(targets.layout, "SourcePackSdkLayout")
    env.expect.that_str(build.argv[2]).equals("pack-sdk-layout")
    env.expect.that_collection(build.argv).contains("tree")
    inputs = paths(build.inputs)
    env.expect.that_collection([path for path in inputs if path.startswith("tests/analysis/sdk_subset_")]).contains_exactly(expected)
    provider = targets.base[MSBuildSdkLayoutInfo]
    env.expect.that_collection(paths(provider.pack_compiler)).contains_exactly([base + path for path in compiler])
    runtime = ["dotnet", "host", "shared", "LICENSE.txt", "ThirdPartyNotices.txt"] if tree else ["dotnet", "host/fxr/core.so", "shared/Microsoft.NETCore.App/core.dll", "shared/Microsoft.AspNetCore.App/web.dll", "LICENSE.txt", "ThirdPartyNotices.txt"]
    env.expect.that_collection(paths(provider.runtime)).contains_exactly([base + path for path in runtime])
    env.expect.that_collection(paths(targets.layout[MSBuildSdkLayoutInfo].runtime)).has_size(3)
    if tree:
        env.expect.that_collection(paths(provider.host_runtime)).contains_exactly([base + path for path in ["dotnet", "host", "shared"]])
        env.expect.that_collection(provider.runtime_roots.keys()).contains_exactly(["dotnet", "host", "shared", "LICENSE.txt", "ThirdPartyNotices.txt"])

def _apphost_inputs(env, targets):
    pack = targets.pack[MSBuildLayoutInfo]
    env.expect.that_bool(pack.directory.is_directory).equals(True)
    env.expect.that_collection(targets.pack[DefaultInfo].files.to_list()).contains_exactly([pack.directory])
    build = action(targets.layout, "SourcePackSdkLayout")
    host = pack.static_files["11.0.1/runtimes/linux-arm64/native/apphost"]
    env.expect.that_collection(build.inputs.to_list()).contains(host)
    env.expect.that_collection(build.inputs.to_list()).not_contains(pack.directory)
    env.expect.that_collection(build.argv).contains(host.path)
    env.expect.that_str(build.argv[2]).equals("pack-sdk-layout")
    env.expect.that_collection(build.argv).contains("file")
    env.expect.that_collection(build.argv).contains("11.0.1/runtimes/linux-arm64/native/apphost")

def _apphost(env, target):
    build = action(target, "MSBuildLayout")
    host = target[MSBuildLayoutInfo].static_files["11.0.1/runtimes/linux-arm64/native/apphost"]
    env.expect.that_collection(build.inputs.to_list()).contains(host)
    env.expect.that_collection(build.argv).contains("layout")

def _runtime_layout(env, target):
    build = action(target, "SourceRuntimeLayout")
    env.expect.that_str(build.argv[2]).equals("source-runtime-layout")
    env.expect.that_str(build.argv[4]).equals("rev")
    files = ["dotnet", "host", "shared", "LICENSE.txt", "ThirdPartyNotices.txt"]
    env.expect.that_collection([path.split("/")[-1] for path in build.argv[5:]]).contains_exactly(files)
    inputs = [path for path in paths(build.inputs) if path.startswith("tests/analysis/sdk_subset_source_input/")]
    env.expect.that_collection([path.split("/")[-1] for path in inputs]).contains_exactly(files)

def _native_sources(env, target):
    build = action(target, "RuntimeNativeSources")
    env.expect.that_str(build.argv[2]).equals("runtime-native-sources")
    env.expect.that_str(build.argv[3]).equals(build.argv[0])
    env.expect.that_str(build.argv[4]).contains("sdk_subset_single_host.layout/Task.dll")
    env.expect.that_collection([file.path for file in build.inputs.to_list()]).contains(build.argv[4].removesuffix("/Task.dll"))
    env.expect.that_collection(build.argv[6:8]).contains_exactly(["rev", "11.0.1"])

def _legacy(env, target):
    inputs = paths(action(target, "SourcePackSdkLayout").inputs)
    env.expect.that_collection([path for path in inputs if path.endswith(".unrelated")]).has_size(0)
    env.expect.that_collection([path for path in inputs if "/Microsoft.NETCore.App.Ref/" in path or "/templates/" in path]).has_size(0)

def _root_base(env, _target):
    dotnet = struct(path = "dotnet", dirname = "", basename = "dotnet", is_directory = False)
    files = [dotnet] + [struct(path = path, is_directory = False) for path in ["host/fxr/core.so", "sdk/compiler.dll", "packs/Microsoft.AspNetCore.App.Ref/ref.dll", "unrelated.txt"]]
    subset = sdk_layout_info(dotnet, files)
    env.expect.that_collection([file.path for file in subset.pack_compiler.to_list()]).contains_exactly(["dotnet", "host/fxr/core.so", "sdk/compiler.dll"])
    env.expect.that_collection([file.path for file in subset.aspnet_ref.to_list()]).contains_exactly(["packs/Microsoft.AspNetCore.App.Ref/ref.dll"])

def sdk_subset_tests(name):
    """Register tree and individual-file SDK composition input controls.

    Args:
        name: Test name prefix.
    """
    native.platform(name = "sdk_subset_linux", constraint_values = ["@platforms//os:linux", "@platforms//cpu:aarch64"])
    settings = _SDK_SUBSET_PLATFORM
    native.alias(name = "sdk_toolchain", actual = ":fake_sdk", tags = ["manual"])
    _packs_rule(name = "sdk_subset_packs", tags = ["manual"])
    for group in ["ref", "runtime", "apphost", "aspnet"]:
        native.filegroup(name = "sdk_subset_" + group, srcs = [":sdk_subset_packs"], output_group = group, tags = ["manual"])
    for kind in ["downloaded", "source"]:
        fixture = "sdk_subset_" + kind + "_input"
        _fixture_rule(name = fixture, trees = kind == "source", tags = ["manual"])
        for group in ["dotnet", "pack_compiler", "aspnet_ref", "runtime"]:
            native.filegroup(name = fixture + "_" + group, srcs = [":" + fixture], output_group = group, tags = ["manual"])
        typed = "sdk_subset_" + kind
        sdk_files(
            name = typed,
            srcs = [":" + fixture],
            dotnet = ":" + fixture + "_dotnet",
            declared_subsets = kind == "downloaded",
            pack_compiler = [":" + fixture + "_pack_compiler"],
            aspnet_ref = [":" + fixture + "_aspnet_ref"],
            runtime = [":" + fixture + "_runtime"],
            tags = ["manual"],
        )
        sdk_files(name = typed + "_forwarded", srcs = [":" + typed], dotnet = ":" + fixture + "_dotnet", tags = ["manual"])
        for replaced in [False, True]:
            layout = typed + ("_replaced" if replaced else "_default")
            runtime_pack_sdk(name = layout, base = native.package_relative_label(":" + typed + "_forwarded"), muxer = ":" + fixture + "_dotnet", references = ":sdk_subset_ref", runtime = ":sdk_subset_runtime", apphost = ":sdk_subset_apphost", aspnet = ":sdk_subset_aspnet" if replaced else None)
            analysis_test(name = name + "_" + kind + ("_replaced" if replaced else "_default"), targets = {"layout": ":" + layout + "_layout", "base": ":" + typed + "_forwarded"}, config_settings = settings, impl = lambda env, targets, tree = kind == "source", replaced = replaced: _subsets(env, targets, tree, replaced))
    msbuild_layout(name = "sdk_subset_single_host", paths = {"dotnet": "11.0.1/runtimes/linux-arm64/native/apphost"}, tags = ["manual"])
    source_runtime_layout(name = "sdk_subset_runtime_layout", controller = ":fake_sdk", sdk = ":sdk_subset_source_forwarded", revision = "rev", tags = ["manual"])
    runtime_native_sources(name = "sdk_subset_native_sources", archive = "dotnet", driver = ":sdk_subset_single_host", revision = "rev", version = "11.0.1", tags = ["manual"])
    analysis_test(name = name + "_runtime_layout", target = ":sdk_subset_runtime_layout", config_settings = settings, impl = _runtime_layout)
    analysis_test(name = name + "_native_sources", target = ":sdk_subset_native_sources", config_settings = settings, impl = _native_sources)
    bootstrap_product(name = "sdk_subset_host_view", actual = ":sdk_subset_single_host", bootstrap = str(Label(":toolchain")), tags = ["manual"])
    runtime_pack_sdk(name = "sdk_subset_host", base = ":sdk_subset_downloaded_input", muxer = ":sdk_subset_downloaded_input_dotnet", references = ":sdk_subset_ref", runtime = ":sdk_subset_runtime", apphost = ":sdk_subset_host_view")
    analysis_test(name = name + "_apphost", target = ":sdk_subset_single_host", config_settings = settings, impl = _apphost)
    analysis_test(name = name + "_apphost_inputs", targets = {"layout": ":sdk_subset_host_layout", "pack": ":sdk_subset_host_view"}, config_settings = settings, impl = _apphost_inputs)
    runtime_pack_sdk(name = "sdk_subset_legacy", base = ":sdk_subset_downloaded_input", muxer = ":sdk_subset_downloaded_input_dotnet", references = ":sdk_subset_ref", runtime = ":sdk_subset_runtime", apphost = ":sdk_subset_apphost")
    analysis_test(name = name + "_legacy", target = ":sdk_subset_legacy_layout", config_settings = settings, impl = _legacy)
    analysis_test(name = name + "_root_base", target = ":fake_sdk", impl = _root_base)
