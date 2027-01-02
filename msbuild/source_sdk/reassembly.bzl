"""Verify and stage native products for framework-dependent VMR execution."""

load("@msbuild_source_pins//:versions.bzl", "RUNTIME_VERSION", "SDK_VERSION", "VMR_REVISION")
load("//msbuild/private:sdk_layout_files.bzl", "MSBuildSdkLayoutInfo", "sdk_layout_info")
load("//msbuild/private:sdk_repositories.bzl", "SDK_PLATFORMS")
load("//msbuild/private:shell_launcher.bzl", "SHELL_TOOLCHAIN")
load("//msbuild/source_native:native_action.bzl", "native_runtime")
load("//msbuild/source_native:source_tools.bzl", "controller_action", "controller_attrs")
load("//msbuild/source_native:vmr.bzl", "VmrSourcesInfo", "runtime_sources")
load("//msbuild/source_native:worker.bzl", "worker_constraints")
load(":producer.bzl", "native_runtime_layout", "source_runtime_layout")
load(":runtime_views.bzl", "NativeRuntimeInfo")
load(":source_action.bzl", "declare_sdk_products")

def _baseline(ctx):
    sha = ctx.attr.sha256
    if len(sha) != 64 or sha.strip("0123456789abcdef"):
        fail("Expected lowercase SHA-256 of the VMR installer")
    products, modes = declare_sdk_products(ctx)
    dotnet = products[0]
    ctx.actions.run_shell(
        toolchain = SHELL_TOOLCHAIN,
        inputs = [ctx.file.archive],
        outputs = products + [modes],
        arguments = [ctx.file.archive.path, sha, dotnet.dirname, modes.path, "debian.13-" + ctx.attr.rid.removeprefix("linux-"), SDK_VERSION, RUNTIME_VERSION, VMR_REVISION],
        command = """set -euo pipefail
umask 022
actual=$(sha256sum < "$1")
if [[ ${actual%% *} != "$2" ]]; then
    echo "VMR installer checksum mismatch" >&2
    exit 1
fi
mkdir -p "$3"
tar --no-same-owner --same-permissions -xzf "$1" -C "$3"
test -x "$3/dotnet"
test -f "$3/sdk/$6/MSBuild.dll"
test -d "$3/packs/Microsoft.NETCore.App.Runtime.$5/$7"
test "$(head -n1 "$3/shared/Microsoft.NETCore.App/$7/.version")" = "$8"
(cd "$3" && LC_ALL=C find . -mindepth 1 -printf '%P\\t%m\\t%l\\t%y\\n' | LC_ALL=C sort) > "$4"
""",
        mnemonic = "SourceSdkNativeBaseline",
        execution_requirements = {"block-network": "1"},
    )
    return [
        DefaultInfo(files = depset(products)),
        OutputGroupInfo(modes = depset([modes])),
        sdk_layout_info(dotnet, products),
    ]

_baseline_rule = rule(
    implementation = _baseline,
    attrs = {
        "archive": attr.label(allow_single_file = [".tar.gz"], mandatory = True),
        "sha256": attr.string(mandatory = True),
        "rid": attr.string(values = ["linux-arm64", "linux-x64"], mandatory = True),
    },
    toolchains = [SHELL_TOOLCHAIN],
)

def native_sdk_baseline(name, archive, sha256, rid, **kwargs):
    """Recover a pinned source-built SDK for native edit qualification.

    Args:
        name: Baseline target for native_runtime_candidate.
        archive: Declared .tar.gz file produced by the VMR SDK installer.
        sha256: Pinned archive digest.
        rid: Linux SDK runtime identifier.
        **kwargs: Common rule attributes.
    """
    _baseline_rule(
        name = name,
        archive = archive,
        sha256 = sha256,
        rid = rid,
        exec_compatible_with = worker_constraints("source_build", rid),
        **kwargs,
    )

# Output group names match native_runtime. The second list covers runtime roots.
# Diagnostic packs are staged separately so no runtime action emits pack links.
_PRODUCTS = {
    "system_native": (["system_native", "system_native_static"], ["shared"]),
    "jit": (["jit"], ["shared"]),
    "coreclr": (["coreclr"], ["shared"]),
    "fxr": (["fxr"], ["host"]),
    "policy": (["policy"], ["shared"]),
    "muxer": (["muxer"], ["dotnet"]),
    "host": (["muxer", "fxr", "policy"], ["dotnet", "host", "shared"]),
}

def _project(ctx):
    # Consume the signature-checked tar(s) in the same configuration as
    # :layout. The split VMR puts src/runtime/src in its runtime component.
    sources = runtime_sources(ctx.attr.prepare)
    baseline = ctx.actions.declare_file(ctx.label.name + "/clean.tar")
    edit = ctx.actions.declare_file(ctx.label.name + "/edit.tar")
    if (ctx.attr.overlay_name == "trace.c") != bool(ctx.file.versions):
        fail("Only a trace.c overlay requires the versions script")
    versions = ctx.files.versions
    ctx.actions.run_shell(
        toolchain = SHELL_TOOLCHAIN,
        inputs = sources.inputs + versions,
        outputs = [baseline],
        arguments = [baseline.path, sources.common.path, sources.runtime.path] + [f.path for f in versions],
        command = """set -euo pipefail
umask 022
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
tar --no-same-owner -xkf "$2" -C "$tmp" src/runtime/eng/{common/native,native}
tar --no-same-owner -xkf "$3" -C "$tmp" src/runtime/src/{native,coreclr}
members=(src)
if [[ $# -eq 4 ]]; then
    cp "$4" "$tmp/versions.sh"
    members+=(versions.sh)
fi
tar --sort=name --mtime=@0 --owner=0 --group=0 --numeric-owner -cf "$1" -C "$tmp" "${members[@]}"
""",
        mnemonic = "SourceSdkNativeSources",
        execution_requirements = {"block-network": "1"},
    )
    ctx.actions.run_shell(
        toolchain = SHELL_TOOLCHAIN,
        inputs = [baseline, ctx.file.replacement],
        outputs = [edit],
        arguments = [baseline.path, edit.path, ctx.file.replacement.path, ctx.attr.overlay_name],
        command = """set -euo pipefail
umask 022
cp --reflink=auto "$1" "$2"
chmod u+w "$2"
tar --append --file="$2" --dereference --mtime=@0 --mode=0644 --owner=0 --group=0 --numeric-owner --transform="s,^.*,$4," -- "$3"
""",
        mnemonic = "SourceSdkNativeOverlay",
        execution_requirements = {"block-network": "1"},
    )
    return [OutputGroupInfo(clean = depset([baseline]), edit = depset([edit]))]

_project_sources = rule(
    implementation = _project,
    attrs = {
        "prepare": attr.label(cfg = "exec", providers = [OutputGroupInfo, VmrSourcesInfo], mandatory = True),
        "overlay_name": attr.string(mandatory = True, values = ["trace.c", "pal_time.c"]),
        "replacement": attr.label(allow_single_file = [".c"], mandatory = True),
        "versions": attr.label(allow_single_file = [".sh"]),
    },
    toolchains = [SHELL_TOOLCHAIN],
)

def _libraries(target, names):
    groups = target[OutputGroupInfo]
    result = []
    for name in names:
        files = getattr(groups, name, depset()).to_list()
        if len(files) != 1 or files[0].is_directory:
            fail("Expected one %s file from %s" % (name, target.label))
        result.append(files[0])
    return result

def _native_files(ctx, shared, products, edited):
    # Split the immutable SDK tree once. Each projection requests just its
    # frameworks and never stages the old System.Native before replacing it.
    root = ctx.label.name + ".generated/"
    jit = ctx.actions.declare_file(root + "libclrjit.so")
    core = ctx.actions.declare_directory(root + "core")
    web = ctx.actions.declare_directory(root + "web")
    ctx.actions.run_shell(
        toolchain = SHELL_TOOLCHAIN,
        inputs = [shared],
        outputs = [jit, core, web],
        arguments = [shared.path, jit.path, core.path, web.path, VMR_REVISION, RUNTIME_VERSION],
        command = """set -eu
umask 022
core=$1/Microsoft.NETCore.App/$6
web=$1/Microsoft.AspNetCore.App/$6
for dir in "$core" "$web"; do
    test "$(head -n1 "$dir/.version")" = "$5"
    test "$(sed -n 2p "$dir/.version")" = "$6"
done
cp -L "$core/libclrjit.so" "$2"
shopt -s dotglob
files=()
for file in "$core"/*; do
    case "${file##*/}" in
        libSystem.Native.so|libclrjit.so) continue ;;
    esac
    files+=("$file")
done
mkdir -p "$3" "$4"
cp -RL "${files[@]}" "$3/"
cp -RL "$web/." "$4/"
""",
        mnemonic = "SourceRuntimeParts",
        execution_requirements = {"block-network": "1"},
    )
    prefix = "shared/Microsoft.NETCore.App/%s/" % RUNTIME_VERSION
    return NativeRuntimeInfo(
        dotnet = products["dotnet"],
        host = products["host"],
        core = core,
        web = web,
        libraries = {prefix + "libSystem.Native.so": edited, prefix + jit.basename: jit},
    )

def _reassemble(ctx):
    sdk = ctx.attr.sdk
    layout = sdk[MSBuildSdkLayoutInfo]
    original = layout.dotnet.dirname
    roots = sdk[DefaultInfo].files.to_list()
    if any([file.dirname != original for file in roots]):
        fail("Expected a VMR SDK with top-level products")
    component = ctx.attr.component
    names, changed = _PRODUCTS[component]
    mutable = [file for file in roots if file.basename in changed]
    if len(mutable) != len(changed) or any([file.is_directory == (file.basename == "dotnet") for file in mutable]):
        fail("Expected VMR top-level products for " + component)
    manifest = sdk[OutputGroupInfo].modes.to_list()
    if len(manifest) != 1:
        fail("Expected the VMR installer modes manifest")

    # Keep all products under one path for muxer discovery.
    products = {}
    for file in roots:
        path = ctx.label.name + "/" + file.basename
        products[file.basename] = ctx.actions.declare_directory(path) if file.is_directory else ctx.actions.declare_file(path)
    dotnet = products["dotnet"]
    modes = ctx.actions.declare_file(ctx.label.name + ".generated/sdk.modes")
    baseline = _libraries(ctx.attr.baseline, names)
    packs = [file for file in roots if file.basename == "packs"]
    if len(packs) != 1 or not packs[0].is_directory:
        fail("Expected the VMR installer packs tree")
    controller_action(
        ctx,
        inputs = roots + manifest + baseline,
        outputs = [products[file.basename] for file in roots if file not in mutable + packs] + [modes],
        arguments = ["sdk-native-base", original, manifest[0].path, dotnet.dirname, ctx.attr.rid, component] + [f.path for f in baseline] + [modes.path],
        mnemonic = "SourceSdkNativeBase",
        execution_requirements = {"block-network": "1"},
    )
    edit = _libraries(ctx.attr.edit, names)
    args = [original, modes.path, dotnet.dirname, ctx.attr.rid, component] + [f.path for f in edit]
    controller_action(
        ctx,
        inputs = mutable + [modes] + edit,
        outputs = [products[file.basename] for file in mutable],
        arguments = ["sdk-native-edit"] + args,
        mnemonic = "SourceSdkNativeEdit",
        execution_requirements = {"block-network": "1"},
    )

    # Pack links address both host and shared. Request both as inputs when
    # staging the diagnostic packs, even with top-level-only cache downloads.
    controller_action(
        ctx,
        inputs = packs + [products["host"], products["shared"], modes] + edit,
        outputs = [products["packs"]],
        arguments = ["sdk-native-packs"] + args,
        mnemonic = "SourceSdkNativePacks",
        execution_requirements = {"block-network": "1"},
    )

    # The inspected layout includes tools statically linked against the original
    # library. Never expose its archive inputs or register it as a compiler.
    runtime = sdk_layout_info(dotnet, products.values()).runtime
    result = [
        DefaultInfo(files = runtime),
        OutputGroupInfo(diagnostic = depset(products.values() + [modes])),
        sdk_layout_info(dotnet, runtime.to_list()),
    ]
    if component == "system_native":
        result.append(_native_files(ctx, layout.runtime_roots["shared"], products, edit[0]))
    return result

_native_layout = rule(
    toolchains = [SHELL_TOOLCHAIN],
    implementation = _reassemble,
    attrs = controller_attrs() | {
        "sdk": attr.label(providers = [MSBuildSdkLayoutInfo, OutputGroupInfo], mandatory = True),
        "baseline": attr.label(providers = [OutputGroupInfo], mandatory = True),
        "edit": attr.label(providers = [OutputGroupInfo], mandatory = True),
        "component": attr.string(values = _PRODUCTS.keys(), mandatory = True),
        "rid": attr.string(values = ["linux-arm64", "linux-x64"], mandatory = True),
    },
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
    _replay(name, prepare, rid, pal_time, "system_native")
    native_runtime_candidate(name, sdk, controller, rid, "system_native", ":" + name + "_clean", ":" + name + "_edit", **kwargs)

def corehost_sdk(name, sdk, prepare, controller, trace, rid, **kwargs):
    """Stage an experimental .NET host rebuilt with a single trace.c edit.

    Args:
        name: Framework-dependent runtime layout target.
        sdk: Clean VMR SDK layout.
        prepare: Matching signed VMR inputs.
        controller: Independent controller.
        trace: File replacing corehost/hostmisc/trace.c.
        rid: Linux SDK runtime identifier.
        **kwargs: Common attributes for the candidate runtime.
    """
    _replay(name, prepare, rid, trace, "host")
    native_runtime_candidate(name, sdk, controller, rid, "host", ":" + name + "_clean", ":" + name + "_edit", **kwargs)

def _replay(name, prepare, rid, replacement, component):
    host = component == "host"
    sources = name + "_sources"
    _project_sources(
        name = sources,
        prepare = prepare,
        replacement = replacement,
        overlay_name = "trace.c" if host else "pal_time.c",
        versions = Label("@msbuild_source_pins//:system-native.sh") if host else None,
        exec_compatible_with = worker_constraints("native_runtime", rid),
        tags = ["manual"],
    )
    for kind in ["clean", "edit"]:
        archive = sources + "_" + kind
        native.filegroup(name = archive, srcs = [":" + sources], output_group = kind, tags = ["manual"])
        native_runtime(
            name = name + "_" + kind,
            rid = rid,
            script = Label(":corehost.sh") if host else Label("@msbuild_source_pins//:system-native.sh"),
            source_archive = ":" + archive,
            products = {
                "muxer": "dotnet",
                "fxr": "libhostfxr.so",
                "policy": "libhostpolicy.so",
            } if host else {
                "system_native": "libSystem.Native.so",
                "system_native_static": "libSystem.Native.a",
            },
            tags = ["manual"],
        )

def native_runtime_candidate(name, sdk, controller, rid, component, baseline, edit, **kwargs):
    """Stage a runtime edit from paired native_runtime output groups.

    Args:
        name: Framework-dependent runtime layout target.
        sdk: Clean VMR SDK layout.
        controller: Independent managed helper toolchain.
        rid: Linux SDK runtime identifier.
        component: system_native, jit, coreclr, muxer, fxr, policy or host.
        baseline: Clean native build, verified against the installed files.
        edit: Edited build of the same component.
        **kwargs: Common attributes for the runtime layout.
    """
    _native_layout(
        name = name + "_diagnostic",
        sdk = sdk,
        component = component,
        baseline = baseline,
        edit = edit,
        controller = controller,
        rid = rid,
        exec_compatible_with = SDK_PLATFORMS[rid],
        tags = ["manual"],
        visibility = ["//visibility:private"],
    )
    layout = native_runtime_layout if component == "system_native" else source_runtime_layout
    layout(
        name = name,
        sdk = ":" + name + "_diagnostic",
        controller = controller,
        revision = VMR_REVISION,
        exec_compatible_with = SDK_PLATFORMS[rid],
        **kwargs,
    )
