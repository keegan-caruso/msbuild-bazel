"""Slow, explicit installer check for the System.Native edit experiment."""

load("//msbuild:defs.bzl", "MSBuildLayoutInfo")
load("//msbuild/private:native_tools.bzl", "NATIVE_TOOLS", "controller_action", "controller_attrs")
load("//msbuild/private:sdk_layout_files.bzl", "MSBuildSdkLayoutInfo")
load("//msbuild/private:shell_launcher.bzl", "SHELL_TOOLCHAIN")
load("//msbuild/source_native:worker.bzl", "worker_constraints")
load(":source_action.bzl", "source_sdk")

def _edited_sources(ctx):
    groups = ctx.attr.prepare[OutputGroupInfo]
    common = groups.sources.to_list()
    components = groups.component_sources.to_list()
    parts = {f.basename: f for f in components}
    if len(common) != 1 or len(components) != 5 or sorted(parts.keys()) != ["aspnetcore.tar", "compiler.tar", "fsharp.tar", "runtime.tar", "windowsdesktop.tar"]:
        fail("System.Native parity requires the component VMR producer")
    edited = ctx.actions.declare_file(ctx.label.name + "/runtime.tar")
    runtime = parts.pop("runtime.tar")
    ctx.actions.run_shell(
        toolchain = SHELL_TOOLCHAIN,
        inputs = [runtime, ctx.file.pal_time],
        outputs = [edited],
        arguments = [runtime.path, ctx.file.pal_time.path, edited.path],
        command = """set -euo pipefail
path=src/runtime/src/native/libs/System.Native/pal_time.c
original=a65a37b6b5acd3a66a61c2b5c3bab34f31ed670f9fd7b854c48a0d60cc48b96d
tar -xOf "$1" "$path" | sha256sum | grep "^$original "
edit=$(sha256sum < "$2")
if [[ $edit == "$original "* ]]; then
    echo "Expected a pal_time.c edit for the independent comparison" >&2
    exit 1
fi
cp --reflink=auto "$1" "$3"
chmod u+w "$3"
tar --delete -f "$3" "$path"
tar --append -f "$3" --dereference --mtime=@315532800 --mode=0644 --owner=0 --group=0 --numeric-owner --transform="s,^.*,$path," -- "$2"
test "$(tar -xOf "$3" "$path" | sha256sum)" = "$edit"
""",
        mnemonic = "SourceSdkRuntimeEdit",
        execution_requirements = {"block-network": "1"},
    )

    return [OutputGroupInfo(
        common = groups.sources,
        bootstrap = groups.bootstrap,
        components = depset([edited] + parts.values()),
    )]

_sources = rule(
    implementation = _edited_sources,
    attrs = {
        "prepare": attr.label(cfg = "exec", providers = [OutputGroupInfo], mandatory = True),
        "pal_time": attr.label(allow_single_file = [".c"], mandatory = True),
    },
    toolchains = [SHELL_TOOLCHAIN],
)

def _compare(ctx):
    diagnostic = ctx.attr.diagnostic
    inputs = diagnostic[OutputGroupInfo].diagnostic
    modes = [file for file in inputs.to_list() if file.basename == "sdk.modes"]
    if len(modes) != 1:
        fail("Expected the private System.Native diagnostic layout")
    args = ["sdk-native-parity", ctx.attr.rid, diagnostic[MSBuildSdkLayoutInfo].dotnet.dirname, modes[0].path]
    transitive = [inputs]
    for target in [ctx.attr.relinked, ctx.attr.reference]:
        manifest = target[OutputGroupInfo].modes
        args += [target[MSBuildSdkLayoutInfo].dotnet.dirname, manifest.to_list()[0].path]
        transitive += [target[DefaultInfo].files, manifest]
    report = ctx.actions.declare_file(ctx.label.name + ".txt")
    controller_action(
        ctx,
        inputs = [],
        transitive = transitive,
        outputs = [report],
        arguments = args + [report.path],
        execution_requirements = {"block-network": "1"},
        mnemonic = "SourceSdkNativeParity",
    )
    return [DefaultInfo(files = depset([report]))]

_parity = rule(
    implementation = _compare,
    attrs = controller_attrs() | {
        "rid": attr.string(values = ["linux-arm64", "linux-x64"], mandatory = True),
    } | {
        name: attr.label(providers = [MSBuildSdkLayoutInfo, OutputGroupInfo], mandatory = True)
        for name in ["diagnostic", "relinked", "reference"]
    },
    toolchains = [NATIVE_TOOLS],
)

def system_native_parity(name, diagnostic, prepare, controller, pal_time, rid):
    """Check a diagnostic layout plus four relinked files against a fresh VMR.

    Args:
        name: Manual verification target. Produces a comparison report only.
        diagnostic: Private diagnostic target of the runtime in this package.
        prepare: Signature-checked component producer's prepare target.
        controller: Independent controller for the comparison.
        pal_time: Same controlled source edit used by the runtime.
        rid: Linux SDK runtime identifier.
    """
    worker = worker_constraints("source_build", rid)
    manual = {"tags": ["manual"], "visibility": ["//visibility:private"]}
    _sources(name = name + "_inputs", prepare = prepare, pal_time = pal_time, exec_compatible_with = worker, **manual)
    for group in ["common", "bootstrap", "components"]:
        native.filegroup(name = name + "_" + group, srcs = [":" + name + "_inputs"], output_group = group, **manual)
    source_sdk(
        name = name + "_relinked",
        rid = rid,
        sources = ":" + name + "_common",
        component_sources = ":" + name + "_components",
        stages = [Label(":runtime.sh"), Label(":compiler.sh")],
        bootstrap = ":" + name + "_bootstrap",
        **manual,
    )

    # Unpack all parts into a fresh VMR without a stage script or handoffs.
    # Concatenating multiple tar archives can leave embedded end markers.
    source_sdk(
        name = name + "_fresh",
        rid = rid,
        sources = ":" + name + "_common",
        component_sources = ":" + name + "_components",
        bootstrap = ":" + name + "_bootstrap",
        **manual,
    )
    _parity(
        name = name,
        rid = rid,
        controller = controller,
        diagnostic = diagnostic,
        relinked = ":" + name + "_relinked",
        reference = ":" + name + "_fresh",
        exec_compatible_with = worker,
        tags = ["manual"],
    )

def _smoke(ctx):
    layout = ctx.attr.sdk[MSBuildSdkLayoutInfo]
    compiler = [f for f in ctx.attr.sdk[DefaultInfo].files.to_list() if f.basename == "sdk"]
    if len(compiler) != 1:
        fail("Expected the original VMR compiler tree")
    runtime = ctx.attr.runtime[MSBuildLayoutInfo].directory
    report = ctx.actions.declare_file(ctx.label.name + ".txt")
    ctx.actions.run_shell(
        toolchain = SHELL_TOOLCHAIN,
        tools = [ctx.file._probe],
        inputs = depset([runtime] + compiler, transitive = [layout.runtime]),
        outputs = [report],
        arguments = [ctx.file._probe.path, layout.dotnet.dirname, runtime.path, ctx.attr.component, report.path],
        command = 'exec /bin/bash "$@"',
        mnemonic = "SourceSdkNativeSmoke",
        execution_requirements = {"block-network": "1"},
    )
    return [DefaultInfo(files = depset([report]))]

_runtime_probe = rule(
    implementation = _smoke,
    attrs = {
        "sdk": attr.label(providers = [MSBuildSdkLayoutInfo], mandatory = True),
        "runtime": attr.label(providers = [MSBuildLayoutInfo], mandatory = True),
        "component": attr.string(values = ["jit", "coreclr", "host"], mandatory = True),
        "_probe": attr.label(default = Label(":native-smoke.sh"), allow_single_file = True),
    },
    toolchains = [SHELL_TOOLCHAIN],
)

def native_runtime_smoke(name, sdk, runtime, component, rid):
    """Check runtime component bytes and loading with the baseline C# compiler.

    Args:
        name: Manual verification target.
        sdk: Clean VMR SDK.
        runtime: Edited framework-dependent runtime.
        component: host, jit or coreclr.
        rid: Linux SDK runtime identifier.
    """
    _runtime_probe(name = name, sdk = sdk, runtime = runtime, component = component, exec_compatible_with = worker_constraints("source_build", rid), tags = ["manual"])
