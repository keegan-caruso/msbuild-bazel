"""Precise pack compiler and runtime subsets for downloaded and tree SDKs."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild:defs.bzl", "MSBuildLayoutInfo", "msbuild_layout")
load("//msbuild/source_native:vmr.bzl", "VmrSourcesInfo", "runtime_sources")
load("//msbuild/source_runtime:bootstrap.bzl", "bootstrap_product")
load("//msbuild/source_runtime:native_product.bzl", "runtime_native_sources")
load("//msbuild/source_runtime:packs.bzl", "runtime_pack_sdk")
load("//msbuild/source_sdk:native_parity.bzl", "native_runtime_smoke", "system_native_parity")
load("//msbuild/source_sdk:producer.bzl", "source_runtime_layout")
load("//msbuild/source_sdk:reassembly.bzl", "corehost_sdk", "native_runtime_candidate", "native_sdk_baseline", "system_native_sdk")
load("//msbuild/testing:internal.bzl", "MSBuildSdkLayoutInfo", "sdk_declared_layout", "sdk_files", "sdk_layout_info")
load(":helpers.bzl", "action", "expose_output_groups", "failure_test", "fixture_files", "paths", "platform_config")

def _fixture(ctx):
    names = [] if ctx.attr.trees else [
        "host/fxr/core.so",
        "shared/Microsoft.NETCore.App/core.dll",
        "shared/Microsoft.AspNetCore.App/web.dll",
        "sdk/11.0.101/Roslyn/csc.dll",
        "packs/Microsoft.AspNetCore.App.Ref/ref.dll",
        "packs/Microsoft.NETCore.App.Ref/ref.dll",
        "templates/template.nupkg",
    ]
    trees = ["host", "shared", "sdk", "packs", "templates"] if ctx.attr.trees else []
    outputs = fixture_files(ctx, ["dotnet"] + names + ["LICENSE.txt", "ThirdPartyNotices.txt"], trees)
    files = outputs.values()
    dotnet = outputs["dotnet"]
    info = sdk_layout_info(dotnet, files)
    unrelated = ctx.actions.declare_file(ctx.label.name + ".unrelated")
    ctx.actions.write(unrelated, "")
    result = [DefaultInfo(files = depset(files + [unrelated])), OutputGroupInfo(
        dotnet = depset([dotnet]),
        pack_compiler = info.pack_compiler,
        aspnet_ref = info.aspnet_ref,
        runtime = info.runtime,
        host_runtime = info.host_runtime,
    )]
    return result + ([info] if ctx.attr.trees else [])

_fixture_rule = rule(implementation = _fixture, attrs = {"trees": attr.bool()})

def _packs(ctx):
    files = fixture_files(ctx, trees = ["ref", "runtime", "apphost", "aspnet"])
    return [DefaultInfo(files = depset(files.values())), OutputGroupInfo(**{name: depset([file]) for name, file in files.items()})]

_packs_rule = rule(implementation = _packs)

def _vmr(ctx):
    files = fixture_files(ctx, ["dotnet", "dnx", "LICENSE.txt", "ThirdPartyNotices.txt"], ["sdk", "shared", "packs", "host"])
    modes = ctx.actions.declare_file(ctx.label.name + ".modes")
    ctx.actions.write(modes, "")
    return [
        DefaultInfo(files = depset(files.values())),
        OutputGroupInfo(modes = depset([modes])),
        sdk_layout_info(files["dotnet"], files.values()),
    ]

_vmr_rule = rule(implementation = _vmr)

def _prepared(ctx):
    parts = ["runtime.tar", "compiler.tar", "aspnetcore.tar", "fsharp.tar", "windowsdesktop.tar"]
    if not ctx.attr.parts:
        parts = []
    files = fixture_files(ctx, ["sources.tar", "bootstrap.tar", "pal_time.c", "installer.tar.gz"] + parts)
    return [VmrSourcesInfo(split_sources = ctx.attr.split_sources), OutputGroupInfo(
        sources = depset([files["sources.tar"]]),
        component_sources = depset([files[name] for name in parts]),
        bootstrap = depset([files["bootstrap.tar"]]),
        pal_time = depset([files["pal_time.c"]]),
        installer = depset([files["installer.tar.gz"]]),
    )]

_prepared_rule = rule(
    implementation = _prepared,
    attrs = {
        "split_sources": attr.bool(mandatory = True),
        "parts": attr.bool(mandatory = True),
    },
)

def _runtime_inputs(ctx):
    sources = runtime_sources(ctx.attr.prepare)
    return [DefaultInfo(files = depset(sources.inputs))]

_runtime_input_rule = rule(implementation = _runtime_inputs, attrs = {"prepare": attr.label(mandatory = True)})

def _runtime_source_tests(name):
    for kind, split, parts, error in [
        ("missing", True, False, "requires exactly one runtime.tar"),
        ("unexpected", False, True, "cannot provide component archives"),
        ("full", False, False, ""),
    ]:
        case = name + "_sources_" + kind
        _prepared_rule(name = case + "_prepare", split_sources = split, parts = parts, tags = ["manual"])
        _runtime_input_rule(name = case, prepare = ":" + case + "_prepare", tags = ["manual"])
        if error:
            failure_test(case + "_test", ":" + case, error)
        else:
            analysis_test(
                name = case + "_test",
                target = ":" + case,
                impl = lambda env, target: env.expect.that_collection([f.basename for f in target[DefaultInfo].files.to_list()]).contains_exactly(["sources.tar"]),
            )

def _native_products(ctx):
    groups = ["jit", "coreclr", "muxer", "fxr", "policy"]
    files = fixture_files(ctx, groups)
    return [OutputGroupInfo(**{name: depset([files[name]]) for name in groups})]

_products = rule(implementation = _native_products)

def _component_edit(env, target, label, component, names, roots):
    step = action(target, "SourceSdkNativeEdit")
    prefix = "tests/analysis/" + label
    required = ["vmr/" + path for path in roots] + ["after/" + path for path in names] + [component + "_diagnostic.generated/sdk.modes"]
    env.expect.that_collection([path.removeprefix(prefix) for path in paths(step.inputs) if path.startswith(prefix)]).contains_exactly(required)
    env.expect.that_collection(paths(step.outputs)).contains_exactly([prefix + component + "_diagnostic/" + root for root in roots])

def _parity(env, targets, label):
    reference = action(targets.fresh, "SourceSdkBuild")
    inputs = paths(reference.inputs)
    env.expect.that_collection([path.split("/")[-1] for path in inputs if path.endswith(".tar")]).contains_exactly([
        "sources.tar",
        "runtime.tar",
        "compiler.tar",
        "fsharp.tar",
        "aspnetcore.tar",
        "bootstrap.tar",
        "windowsdesktop.tar",
    ])
    env.expect.that_collection(inputs).contains("tests/analysis/" + label + "parity_inputs/runtime.tar")
    env.expect.that_collection([arg for arg in reference.argv if arg == "--source-part"]).contains_exactly(["--source-part"] * 5)
    env.expect.that_bool("--stage" in reference.argv or "--input" in reference.argv).equals(False)
    relink = action(targets.relinked, "SourceSdkComponentRuntime")
    env.expect.that_collection(paths(relink.inputs)).contains("tests/analysis/" + label + "parity_inputs/runtime.tar")
    compare = action(targets.check, "SourceSdkNativeParity")
    env.expect.that_collection(paths(compare.outputs)).contains_exactly(["tests/analysis/" + label + "parity.txt"])
    env.expect.that_collection([file.dirname.split("/")[-1] for file in compare.inputs.to_list() if file.basename == "sdk.modes"]).contains_exactly([
        label + "candidate_diagnostic.generated",
        label + "parity_relinked.generated",
        label + "parity_fresh.generated",
    ])

def _native_host(env, targets):
    overlay = action(targets.sources, "SourceSdkNativeOverlay")
    env.expect.that_str(overlay.argv[-1]).equals("trace.c")
    for kind in ["clean", "edit"]:
        host = action(getattr(targets, kind), "RuntimeNative")
        env.expect.that_collection([f.basename for f in host.inputs.to_list()]).contains("corehost.sh")
        env.expect.that_collection([f.basename for f in host.outputs.to_list()]).contains_exactly(["dotnet", "libhostfxr.so", "libhostpolicy.so", "runtime.tar"])
    probe = action(targets.probe, "SourceSdkNativeSmoke")
    env.expect.that_collection([f.basename for f in probe.inputs.to_list() if f.is_directory]).contains_exactly(["sdk", "host", "shared", targets.runtime.label.name])

def _native_edit(env, targets, label):
    prefix = "tests/analysis/" + label
    source = action(targets.sources, "SourceSdkNativeSources")
    overlay = action(targets.sources, "SourceSdkNativeOverlay")
    env.expect.that_collection(paths(source.inputs)).contains_exactly([prefix + "prepare/sources.tar", prefix + "prepare/runtime.tar"])
    env.expect.that_collection(paths(overlay.inputs)).contains_exactly([prefix + "candidate_sources/clean.tar", prefix + "prepare/pal_time.c"])
    for kind in ["clean", "edit"]:
        inputs = action(getattr(targets, kind), "RuntimeNative").inputs
        env.expect.that_collection([path for path in paths(inputs) if path.startswith(prefix)]).contains_exactly([prefix + "candidate_sources/" + kind + ".tar"])
    target = targets.diagnostic
    base = action(target, "SourceSdkNativeBase")
    edit = action(target, "SourceSdkNativeEdit")
    clean = ["candidate_clean.generated/libSystem.Native.so", "candidate_clean.generated/libSystem.Native.a"]
    changed = ["candidate_edit.generated/libSystem.Native.so", "candidate_edit.generated/libSystem.Native.a"]
    runtime = ["dotnet", "host", "shared", "LICENSE.txt", "ThirdPartyNotices.txt"]
    roots = ["vmr/" + path for path in runtime + ["dnx", "sdk", "packs"]]
    packs = action(target, "SourceSdkNativePacks")
    for step, files in [
        (base, roots + ["vmr.modes"] + clean),
        (edit, ["vmr/shared", "candidate_diagnostic.generated/sdk.modes"] + changed),
        (packs, ["vmr/packs", "candidate_diagnostic/host", "candidate_diagnostic/shared", "candidate_diagnostic.generated/sdk.modes"] + changed),
    ]:
        inputs = [path.removeprefix(prefix) for path in paths(step.inputs) if path.startswith(prefix)]
        env.expect.that_collection(inputs).contains_exactly(files)
    root = prefix + "candidate_diagnostic/"
    env.expect.that_collection(paths(edit.outputs)).contains_exactly([root + "shared"])
    env.expect.that_collection(paths(packs.outputs)).contains_exactly([root + "packs"])
    env.expect.that_bool(hasattr(target[OutputGroupInfo], "modes")).equals(False)
    env.expect.that_collection(paths(target[DefaultInfo].files)).contains_exactly([root + name for name in runtime])
    layout = action(targets.layout, "SourceRuntimeLayout")
    env.expect.that_collection([path for path in paths(layout.inputs) if path.startswith(prefix)]).contains_exactly([root + name for name in runtime])
    env.expect.that_collection(paths(targets.layout[DefaultInfo].files)).contains_exactly([prefix + "candidate"])
    env.expect.that_bool(MSBuildSdkLayoutInfo in targets.layout).equals(False)

def _baseline(env, target, rid):
    step = action(target, "SourceSdkNativeBaseline")
    env.expect.that_collection(paths(step.inputs)).contains_exactly([target[MSBuildSdkLayoutInfo].dotnet.short_path.replace("baseline/dotnet", "prepare/installer.tar.gz")])
    env.expect.that_collection(step.argv).contains("debian.13-" + rid.removeprefix("linux-"))
    env.expect.that_collection([f.basename for f in target[OutputGroupInfo].modes.to_list()]).contains_exactly(["sdk.modes"])
    env.expect.that_collection([f.basename for f in target[MSBuildSdkLayoutInfo].runtime.to_list()]).contains_exactly(["dotnet", "host", "shared", "LICENSE.txt", "ThirdPartyNotices.txt"])

def _source_payload(target):
    root = "tests/analysis/" + target.label.name + ".tools/"
    return [root + file for file in ["SourceTools.dll", "SourceTools.deps.json", "SourceTools.runtimeconfig.json", "System.CommandLine.dll"]]

def _subsets(env, targets, tree, replaced):
    base = "tests/analysis/sdk_subset_" + ("source" if tree else "downloaded") + "_input/"
    compiler = ["dotnet", "host", "shared", "sdk"] if tree else ["dotnet", "host/fxr/core.so", "shared/Microsoft.NETCore.App/core.dll", "shared/Microsoft.AspNetCore.App/web.dll", "sdk/11.0.101/Roslyn/csc.dll"]
    aspnet = ["packs"] if tree else ["packs/Microsoft.AspNetCore.App.Ref/ref.dll"]
    expected = [base + path for path in compiler + ([] if replaced else aspnet)]
    packs = "tests/analysis/sdk_subset_packs/"
    expected += [packs + name for name in ["ref", "runtime", "apphost"] + (["aspnet"] if replaced else [])]
    expected += _source_payload(targets.controller)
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

def _apphost_inputs(env, targets, rid):
    member = "11.0.1/runtimes/%s/native/apphost" % rid
    pack = targets.pack[MSBuildLayoutInfo]
    env.expect.that_bool(pack.directory.is_directory).equals(True)
    env.expect.that_collection(targets.pack[DefaultInfo].files.to_list()).contains_exactly([pack.directory])
    build = action(targets.layout, "SourcePackSdkLayout")
    host = pack.static_files[member]
    env.expect.that_collection(build.inputs.to_list()).contains(host)
    env.expect.that_collection(build.inputs.to_list()).not_contains(pack.directory)
    env.expect.that_collection(build.argv).contains(host.path)
    env.expect.that_str(build.argv[2]).equals("pack-sdk-layout")
    env.expect.that_collection(build.argv).contains("file")
    env.expect.that_collection(build.argv).contains(member)

def _apphost(env, target, rid):
    build = action(target, "MSBuildLayout")
    host = target[MSBuildLayoutInfo].static_files["11.0.1/runtimes/%s/native/apphost" % rid]
    env.expect.that_collection(build.inputs.to_list()).contains(host)
    env.expect.that_collection(build.argv).contains("layout")

def _source_bootstrap(env, targets):
    for target, consumer, mnemonic in [
        (targets.controller, targets.layout, "SourceRuntimeLayout"),
        (targets.native, targets.native, "RuntimeNativeSources"),
    ]:
        bootstrap = action(target, "MSBuildSourceToolsBootstrap")
        inputs = paths(bootstrap.inputs)
        env.expect.that_collection(inputs).contains_at_least(["tests/analysis/dotnet", "tests/analysis/sdk.txt", "tools/SourceTools/SourceTools.csproj"])
        env.expect.that_collection(inputs).not_contains("tests/analysis/Runner.dll")
        env.expect.that_collection([path for path in inputs if path.startswith("tools/")]).contains_exactly([
            path
            for path in paths(targets.sources[DefaultInfo].files)
            if path.startswith("tools/SourceTools/")
        ])
        payload = _source_payload(target)
        env.expect.that_collection(paths(bootstrap.outputs)).contains_exactly(payload)
        step = action(consumer, mnemonic)
        env.expect.that_collection(paths(step.inputs)).contains_at_least(payload + ["tests/analysis/dotnet", "tests/analysis/shared/Microsoft.NETCore.App/mock"])
        for excluded in ["tests/analysis/Runner.dll", "tests/analysis/sdk.txt", "tools/SourceTools/SourceTools.csproj"]:
            env.expect.that_collection(paths(step.inputs)).not_contains(excluded)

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
    env.expect.that_bool(build.argv[1].endswith("/SourceTools.dll")).equals(True)
    env.expect.that_str(build.argv[2]).equals("runtime-native-sources")
    env.expect.that_str(build.argv[3]).equals("tests/analysis/dotnet")
    env.expect.that_collection(build.argv[4:6]).contains_exactly(["rev", "11.0.1"])

def _root_base(env, _target):
    dotnet = struct(path = "dotnet", dirname = "", basename = "dotnet", is_directory = False)
    files = [dotnet] + [struct(path = path, is_directory = False) for path in ["host/fxr/core.so", "sdk/compiler.dll", "packs/Microsoft.AspNetCore.App.Ref/ref.dll", "unrelated.txt"]]
    subset = sdk_layout_info(dotnet, files)
    env.expect.that_collection([file.path for file in subset.pack_compiler.to_list()]).contains_exactly(["dotnet", "host/fxr/core.so", "sdk/compiler.dll"])
    env.expect.that_collection([file.path for file in subset.aspnet_ref.to_list()]).contains_exactly(["packs/Microsoft.AspNetCore.App.Ref/ref.dll"])

def _reassembly_tests(name, suffix, rid, platform):
    prefix = "sdk_native" + suffix + "_"
    settings = platform_config(platform, platform)
    _vmr_rule(name = prefix + "vmr", tags = ["manual"])
    _products(name = prefix + "before", tags = ["manual"])
    _products(name = prefix + "after", tags = ["manual"])
    for component, groups, roots in [
        ("jit", ["jit"], ["shared"]),
        ("coreclr", ["coreclr"], ["shared"]),
        ("muxer", ["muxer"], ["dotnet"]),
        ("fxr", ["fxr"], ["host"]),
        ("policy", ["policy"], ["shared"]),
        ("host", ["muxer", "fxr", "policy"], ["dotnet", "host", "shared"]),
    ]:
        native_runtime_candidate(
            name = prefix + component,
            sdk = ":" + prefix + "vmr",
            controller = ":fake_controller",
            baseline = ":" + prefix + "before",
            edit = ":" + prefix + "after",
            component = component,
            rid = rid,
            tags = ["manual"],
        )
        analysis_test(
            name = name + "_native_" + component + suffix,
            target = ":" + prefix + component + "_diagnostic",
            config_settings = settings,
            impl = lambda env, target, c = component, g = groups, r = roots: _component_edit(env, target, prefix, c, g, r),
        )
    _prepared_rule(name = prefix + "prepare", split_sources = True, parts = True, tags = ["manual"])
    expose_output_groups(prefix + "prepare", ["pal_time", "installer"])
    host = prefix + "host_runtime"
    corehost_sdk(
        name = host,
        sdk = ":" + prefix + "vmr",
        prepare = ":" + prefix + "prepare",
        trace = ":" + prefix + "prepare_pal_time",
        controller = ":fake_controller",
        rid = rid,
        tags = ["manual"],
    )
    native_runtime_smoke(name = host + "_probe", sdk = ":" + prefix + "vmr", runtime = ":" + host, component = "host", rid = rid)
    analysis_test(
        name = name + "_native_host_probe" + suffix,
        targets = {
            "runtime": ":" + host,
            "clean": ":" + host + "_clean",
            "edit": ":" + host + "_edit",
            "sources": ":" + host + "_sources",
            "probe": ":" + host + "_probe",
        },
        config_settings = platform_config(platform, "//msbuild/source_native:source_build" + suffix + "_platform"),
        impl = _native_host,
    )
    native_sdk_baseline(name = prefix + "baseline", archive = ":" + prefix + "prepare_installer", sha256 = "a" * 64, rid = rid, tags = ["manual"])
    analysis_test(
        name = name + "_native_baseline" + suffix,
        target = ":" + prefix + "baseline",
        config_settings = platform_config(platform, "//msbuild/source_native:source_build" + suffix + "_platform"),
        impl = lambda env, target: _baseline(env, target, rid),
    )
    system_native_sdk(
        name = prefix + "candidate",
        sdk = ":" + prefix + "vmr",
        prepare = ":" + prefix + "prepare",
        pal_time = ":" + prefix + "prepare_pal_time",
        controller = ":fake_controller",
        rid = rid,
        tags = ["manual"],
    )
    analysis_test(
        name = name + "_native_edit" + suffix,
        targets = {
            "layout": ":" + prefix + "candidate",
            "diagnostic": ":" + prefix + "candidate_diagnostic",
            "sources": ":" + prefix + "candidate_sources",
            "clean": ":" + prefix + "candidate_clean",
            "edit": ":" + prefix + "candidate_edit",
        },
        config_settings = platform_config(platform, "//msbuild/source_native:native_runtime" + suffix + "_platform"),
        impl = lambda env, targets: _native_edit(env, targets, prefix),
    )
    system_native_parity(
        name = prefix + "parity",
        diagnostic = ":" + prefix + "candidate_diagnostic",
        prepare = ":" + prefix + "prepare",
        controller = ":fake_controller",
        pal_time = ":" + prefix + "prepare_pal_time",
        rid = rid,
    )
    analysis_test(
        name = name + "_native_parity" + suffix,
        targets = {
            "fresh": ":" + prefix + "parity_fresh",
            "relinked": ":" + prefix + "parity_relinked",
            "check": ":" + prefix + "parity",
        },
        config_settings = platform_config(platform, "//msbuild/source_native:source_build" + suffix + "_platform"),
        impl = lambda env, targets: _parity(env, targets, prefix),
    )

def sdk_subset_tests(name):
    """Register tree and individual-file SDK composition input controls.

    Args:
        name: Test name prefix.
    """
    _runtime_source_tests(name)
    native.platform(name = "sdk_subset_linux", constraint_values = ["@platforms//os:linux", "@platforms//cpu:aarch64"])
    settings = platform_config(":sdk_subset_linux", ":sdk_subset_linux")
    native.alias(name = "sdk_toolchain", actual = ":fake_sdk", tags = ["manual"])
    _packs_rule(name = "sdk_subset_packs", tags = ["manual"])
    expose_output_groups("sdk_subset_packs", ["ref", "runtime", "apphost", "aspnet"], prefix = "sdk_subset")
    for kind in ["downloaded", "source"]:
        fixture = "sdk_subset_" + kind + "_input"
        _fixture_rule(name = fixture, trees = kind == "source", tags = ["manual"])
        expose_output_groups(fixture, ["dotnet", "pack_compiler", "aspnet_ref", "runtime", "host_runtime"])
        typed = "sdk_subset_" + kind
        common = dict(name = typed, srcs = [":" + fixture], dotnet = ":" + fixture + "_dotnet", tags = ["manual"])
        if kind == "downloaded":
            sdk_declared_layout(
                pack_compiler = [":" + fixture + "_pack_compiler"],
                aspnet_ref = [":" + fixture + "_aspnet_ref"],
                runtime = [":" + fixture + "_runtime"],
                host_runtime = [":" + fixture + "_host_runtime"],
                **common,
            )
        else:
            sdk_files(**common)
        sdk_files(name = typed + "_forwarded", srcs = [":" + typed], dotnet = ":" + fixture + "_dotnet", tags = ["manual"])
        for replaced in [False, True]:
            layout = typed + ("_replaced" if replaced else "_default")
            runtime_pack_sdk(name = layout, base = native.package_relative_label(":" + typed + "_forwarded"), muxer = ":" + fixture + "_dotnet", references = ":sdk_subset_ref", runtime = ":sdk_subset_runtime", apphost = ":sdk_subset_apphost", aspnet = ":sdk_subset_aspnet" if replaced else None)
            analysis_test(name = name + "_" + kind + ("_replaced" if replaced else "_default"), targets = {"layout": ":" + layout + "_layout", "controller": ":" + layout + "_controller", "base": ":" + typed + "_forwarded"}, config_settings = settings, impl = lambda env, targets, tree = kind == "source", replaced = replaced: _subsets(env, targets, tree, replaced))
    source_runtime_layout(name = "sdk_subset_runtime_layout", controller = ":fake_controller", sdk = ":sdk_subset_source_forwarded", revision = "rev", tags = ["manual"])
    runtime_native_sources(name = "sdk_subset_native_sources", archive = "dotnet", revision = "rev", version = "11.0.1", tags = ["manual"])
    analysis_test(
        name = name + "_source_bootstrap",
        targets = {
            "controller": ":fake_controller",
            "layout": ":sdk_subset_runtime_layout",
            "native": ":sdk_subset_native_sources",
            "sources": "//tools/SourceTools:sources",
        },
        config_settings = settings,
        impl = _source_bootstrap,
    )
    analysis_test(name = name + "_runtime_layout", target = ":sdk_subset_runtime_layout", config_settings = settings, impl = _runtime_layout)
    analysis_test(name = name + "_native_sources", target = ":sdk_subset_native_sources", config_settings = settings, impl = _native_sources)
    native.platform(name = "sdk_subset_linux_x64", constraint_values = ["@platforms//os:linux", "@platforms//cpu:x86_64"])
    for suffix, rid in [("", "linux-arm64"), ("_x64", "linux-x64")]:
        platform = ":sdk_subset_linux" + suffix
        _reassembly_tests(name, suffix, rid, platform)
        config = platform_config(platform, platform)
        pack = "sdk_subset_single_host" + suffix
        view = "sdk_subset_host_view" + suffix
        layout = "sdk_subset_host" + suffix
        msbuild_layout(name = pack, paths = {"dotnet": "11.0.1/runtimes/%s/native/apphost" % rid}, tags = ["manual"])
        bootstrap_product(name = view, actual = ":" + pack, bootstrap = str(Label(":toolchain")), tags = ["manual"])
        runtime_pack_sdk(name = layout, runtime_identifier = rid, base = ":sdk_subset_downloaded", muxer = ":sdk_subset_downloaded_input_dotnet", references = ":sdk_subset_ref", runtime = ":sdk_subset_runtime", apphost = ":" + view)
        analysis_test(name = name + "_apphost" + suffix, target = ":" + pack, config_settings = config, impl = lambda env, target, platform_rid = rid: _apphost(env, target, platform_rid))
        analysis_test(name = name + "_apphost_inputs" + suffix, targets = {"layout": ":" + layout + "_layout", "pack": ":" + view}, config_settings = config, impl = lambda env, targets, platform_rid = rid: _apphost_inputs(env, targets, platform_rid))
    runtime_pack_sdk(name = "sdk_subset_legacy", base = ":sdk_subset_downloaded_input", muxer = ":sdk_subset_downloaded_input_dotnet", references = ":sdk_subset_ref", runtime = ":sdk_subset_runtime", apphost = ":sdk_subset_apphost")
    failure_test(name + "_untyped_pack_base", ":sdk_subset_legacy_layout", "MSBuildSdkLayoutInfo", settings)
    analysis_test(name = name + "_root_base", target = ":fake_sdk", impl = _root_base)
