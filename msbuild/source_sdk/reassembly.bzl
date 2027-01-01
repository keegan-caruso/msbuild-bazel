"""Opt-in reassembly of the installed VMR SDK after a System.Native edit."""

load("//msbuild/private:native_tools.bzl", "NATIVE_TOOLS", "controller_action", "controller_attrs")
load("//msbuild/private:sdk_layout_files.bzl", "MSBuildSdkLayoutInfo", "sdk_layout_info")
load("//msbuild/private:sdk_repositories.bzl", "SDK_PLATFORMS")
load("//msbuild/private:shell_launcher.bzl", "SHELL_TOOLCHAIN")
load("//msbuild/source_native:native_action.bzl", "native_runtime")
load("//msbuild/source_native:worker.bzl", "worker_constraints")
load(":producer.bzl", "source_runtime_layout")

def _project(ctx):
    # Consume the signature-checked tar(s) in the same configuration as
    # :layout. The split VMR puts src/runtime/src in its runtime component.
    groups = ctx.attr.prepare[OutputGroupInfo]
    common = groups.sources.to_list()
    parts = [f for f in groups.component_sources.to_list() if f.basename == "runtime.tar"]
    if len(common) != 1 or len(parts) > 1:
        fail("Expected VMR sources and at most one runtime component")
    baseline = ctx.actions.declare_file(ctx.label.name + "/clean.tar")
    edit = ctx.actions.declare_file(ctx.label.name + "/edit.tar")
    ctx.actions.run_shell(
        toolchain = SHELL_TOOLCHAIN,
        inputs = common + parts,
        outputs = [baseline],
        arguments = [baseline.path, common[0].path, (parts or common)[0].path],
        command = """set -euo pipefail
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
tar -xkf "$2" -C "$tmp" src/runtime/eng/{common/native,native}
tar -xkf "$3" -C "$tmp" src/runtime/src/{native,coreclr}
tar --sort=name --mtime=@0 --owner=0 --group=0 --numeric-owner -cf "$1" -C "$tmp" src
""",
        mnemonic = "SourceSdkNativeSources",
        execution_requirements = {"block-network": "1"},
    )
    ctx.actions.run_shell(
        toolchain = SHELL_TOOLCHAIN,
        inputs = [baseline, ctx.file.pal_time],
        outputs = [edit],
        arguments = [baseline.path, edit.path, ctx.file.pal_time.path],
        command = """set -euo pipefail
cp --reflink=auto "$1" "$2"
chmod u+w "$2"
tar --append --file="$2" --dereference --mtime=@0 --mode=0644 --owner=0 --group=0 --numeric-owner --transform='s,^.*,pal_time.c,' -- "$3"
""",
        mnemonic = "SourceSdkNativeOverlay",
        execution_requirements = {"block-network": "1"},
    )
    return [OutputGroupInfo(clean = depset([baseline]), edit = depset([edit]))]

_project_sources = rule(
    implementation = _project,
    attrs = {
        "prepare": attr.label(cfg = "exec", providers = [OutputGroupInfo], mandatory = True),
        "pal_time": attr.label(allow_single_file = [".c"], mandatory = True),
    },
    toolchains = [SHELL_TOOLCHAIN],
)

def _libraries(target):
    groups = target[OutputGroupInfo]
    result = []
    for name in ["system_native", "system_native_static"]:
        files = getattr(groups, name, depset()).to_list()
        if len(files) != 1 or files[0].is_directory:
            fail("Expected one %s file from %s" % (name, target.label))
        result.append(files[0])
    return result

def _reassemble(ctx):
    sdk = ctx.attr.sdk
    layout = sdk[MSBuildSdkLayoutInfo]
    original = layout.dotnet.dirname
    roots = sdk[DefaultInfo].files.to_list()
    if any([file.dirname != original for file in roots]):
        fail("Expected a VMR SDK with top-level products")
    mutable = [file for file in roots if file.basename in ["packs", "shared"]]
    if len(mutable) != 2 or not all([file.is_directory for file in mutable]):
        fail("Expected VMR shared and packs trees")
    manifest = sdk[OutputGroupInfo].modes.to_list()
    if len(manifest) != 1:
        fail("Expected the VMR installer modes manifest")

    # Keep all products under one path for muxer discovery. The second action
    # only needs to rematerialize trees containing the changed payloads.
    products = {}
    for file in roots:
        path = ctx.label.name + "/" + file.basename
        products[file.basename] = ctx.actions.declare_directory(path) if file.is_directory else ctx.actions.declare_file(path)
    dotnet = products["dotnet"]
    modes = ctx.actions.declare_file(ctx.label.name + ".generated/sdk.modes")
    baseline = _libraries(ctx.attr.baseline)
    controller_action(
        ctx,
        inputs = roots + manifest + baseline,
        outputs = [products[file.basename] for file in roots if file not in mutable] + [modes],
        arguments = ["sdk-native-base", original, manifest[0].path, dotnet.dirname, ctx.attr.rid, baseline[0].path, baseline[1].path, modes.path],
        mnemonic = "SourceSdkNativeBase",
        execution_requirements = {"block-network": "1"},
    )
    edit = _libraries(ctx.attr.edit)
    controller_action(
        ctx,
        inputs = mutable + [modes] + edit,
        outputs = [products[file.basename] for file in mutable],
        arguments = ["sdk-native-edit", original, modes.path, dotnet.dirname, ctx.attr.rid, edit[0].path, edit[1].path],
        mnemonic = "SourceSdkNativeEdit",
        execution_requirements = {"block-network": "1"},
    )

    # The inspected layout includes tools statically linked against the original
    # library. Never expose its archive inputs or register it as a compiler.
    runtime = sdk_layout_info(dotnet, products.values()).runtime
    return [
        DefaultInfo(files = runtime),
        OutputGroupInfo(diagnostic = depset(products.values() + [modes])),
        sdk_layout_info(dotnet, runtime.to_list()),
    ]

_system_native_sdk = rule(
    implementation = _reassemble,
    attrs = controller_attrs() | {
        "sdk": attr.label(providers = [MSBuildSdkLayoutInfo, OutputGroupInfo], mandatory = True),
        "baseline": attr.label(providers = [OutputGroupInfo], mandatory = True),
        "edit": attr.label(providers = [OutputGroupInfo], mandatory = True),
        "rid": attr.string(values = ["linux-arm64", "linux-x64"], mandatory = True),
    },
    toolchains = [NATIVE_TOOLS],
)

def system_native_sdk(name, sdk, prepare, controller, pal_time, rid, **kwargs):
    """Stage an experimental framework-dependent runtime for a pal_time.c edit.

    The private diagnostic layout leaves four statically linked products from
    the original build (singlefilehost, ilc, libaspnetcoretools.so and
    libdotnet-aot.so). Use the full VMR producer for an SDK or distribution.

    Args:
        name: Candidate runtime layout target.
        sdk: VMR layout target.
        prepare: Same VMR producer's prepare target.
        controller: Producer's independent bootstrap controller.
        pal_time: File replacing System.Native/pal_time.c in the candidate only.
        rid: Linux SDK runtime identifier.
        **kwargs: Common attributes for the candidate runtime.
    """
    sources = name + "_sources"
    _project_sources(
        name = sources,
        prepare = prepare,
        pal_time = pal_time,
        exec_compatible_with = worker_constraints("native_runtime", rid),
        tags = ["manual"],
    )
    for kind in ["clean", "edit"]:
        archive = sources + "_" + kind
        native.filegroup(name = archive, srcs = [":" + sources], output_group = kind, tags = ["manual"])
        native_runtime(
            name = name + "_" + kind,
            rid = rid,
            script = Label(":system-native.sh"),
            source_archive = ":" + archive,
            products = {
                "system_native": "libSystem.Native.so",
                "system_native_static": "libSystem.Native.a",
            },
            tags = ["manual"],
        )
    _system_native_sdk(
        name = name + "_diagnostic",
        sdk = sdk,
        baseline = ":" + name + "_clean",
        edit = ":" + name + "_edit",
        controller = controller,
        rid = rid,
        exec_compatible_with = SDK_PLATFORMS[rid],
        tags = ["manual"],
        visibility = ["//visibility:private"],
    )
    source_runtime_layout(
        name = name,
        sdk = ":" + name + "_diagnostic",
        controller = controller,
        revision = "d203efbcc95e6e682202de9bfe890a1bfd20a3f9",
        exec_compatible_with = SDK_PLATFORMS[rid],
        **kwargs,
    )
