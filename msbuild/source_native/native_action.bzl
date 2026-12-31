"""CMake bootstrap on the pinned Linux worker."""

load("@rules_msbuild//msbuild:defs.bzl", "MSBuildLayoutInfo", "msbuild_graph", "msbuild_graph_layout")
load("@rules_msbuild//msbuild/source_native:worker.bzl", "SOURCE_WORKER")

_TOOLCHAIN = "@rules_msbuild//msbuild:toolchain_type"

def _native_runtime(ctx):
    tc = ctx.toolchains[_TOOLCHAIN]
    runtime = ctx.attr.driver[MSBuildLayoutInfo].directory
    assembly = ctx.attr.driver_assembly
    if not assembly or "/" in assembly or "\\" in assembly or assembly in [".", ".."]:
        fail("Native driver assembly must be a file stem")
    names = ["runtime.tar"] + ctx.attr.products.values()
    if not ctx.attr.products or len(names) != len({name: True for name in names}) or any(["/" in name or name in ["", ".", ".."] for name in names]):
        fail("Native product names must be unique file names")
    outputs = [ctx.actions.declare_file(ctx.label.name + ".generated/" + name) for name in names]
    inputs = [ctx.file._worker_pin, ctx.file.source_archive, ctx.file.script]
    arguments = [runtime.path + "/" + assembly + ".dll", "--worker", ctx.file._worker_pin.path, ctx.file.source_archive.path, ctx.file.script.path]
    arguments += [file.path for file in outputs]
    ctx.actions.run(
        executable = tc.dotnet,
        arguments = arguments,
        inputs = inputs,
        toolchain = _TOOLCHAIN,
        tools = depset([runtime], transitive = [tc.runtime]),
        outputs = outputs,
        mnemonic = "RuntimeNative",
        execution_requirements = {"block-network": "1"},
        env = {"LANG": "C.UTF-8", "TZ": "UTC"},
    )
    groups = {group: depset([outputs[i + 1]]) for i, group in enumerate(ctx.attr.products)}
    return [DefaultInfo(files = depset(outputs)), OutputGroupInfo(**groups)]

native_runtime = rule(
    implementation = _native_runtime,
    exec_compatible_with = SOURCE_WORKER,
    attrs = {
        "products": attr.string_dict(default = {"coreclr": "libcoreclr.so", "jit": "libclrjit.so", "host": "corerun"}),
        "driver_assembly": attr.string(default = "Task"),
        "driver": attr.label(providers = [MSBuildLayoutInfo], cfg = "exec", mandatory = True),
        "_worker_pin": attr.label(default = Label("@rules_msbuild//msbuild:debian-trixie.sha256"), allow_single_file = True),
        "source_archive": attr.label(allow_single_file = True, mandatory = True),
        "script": attr.label(allow_single_file = True, mandatory = True),
    },
    toolchains = [_TOOLCHAIN],
)

def native_graph_driver(name, sources = []):
    """Compile the SDK-only driver in an isolated declared graph workspace.

    Args:
        name: Driver layout target name.
        sources: Additional declared driver sources.
    """
    msbuild_graph(
        name = name + "_build",
        contract = "driver-contract.json",
        source_root = native.package_name(),
        srcs = ["Task.csproj", "NativeBuild.cs"] + sources,
        project_outputs = {"Task.csproj|net11.0": ["bin/Release/net11.0", "Task.dll", "Exe"]},
    )
    msbuild_graph_layout(name = name, graph = ":" + name + "_build", project = "Task.csproj", framework = "net11.0")
