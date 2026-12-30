"""CMake bootstrap on the pinned Linux worker."""

load("@rules_msbuild//msbuild:defs.bzl", "MSBuildLayoutInfo", "msbuild_graph", "msbuild_graph_layout")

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
    inputs = [runtime, ctx.file.source_archive] + ctx.files.script
    arguments = [runtime.path + "/" + assembly + ".dll"]
    requirements = {"block-network": "1"}
    if ctx.file.toolchain_archive or ctx.file.sandbox:
        # Compatibility for the archived inputs in tests/runtime and scripts/source_runtime.
        if not ctx.file.toolchain_archive or not ctx.file.sandbox:
            fail("Archived tools require both the launcher and toolchain archive")
        inputs += [ctx.file.sandbox, ctx.file.toolchain_archive]
        arguments += [ctx.file.sandbox.path, ctx.file.toolchain_archive.path, ctx.file.source_archive.path, "/source/build-native.sh"]
        arguments += [file.path for file in outputs]
        if ctx.file.script:
            arguments += ["--script-file", ctx.file.script.path]
        if ctx.attr.system_bwrap:
            arguments.append("--system-bwrap")
        requirements.update({"no-sandbox": "1", "no-remote-exec": "1"})
    else:
        if not ctx.file.script or ctx.attr.system_bwrap:
            fail("Native runtime builds require a script and the Debian 13 worker")
        inputs.append(ctx.file._worker_pin)
        arguments += ["--worker", ctx.file._worker_pin.path, ctx.file.source_archive.path, ctx.file.script.path]
        arguments += [file.path for file in outputs]
    ctx.actions.run(
        executable = tc.dotnet,
        arguments = arguments,
        inputs = depset(inputs, transitive = [tc.runtime]),
        outputs = outputs,
        mnemonic = "RuntimeNative",
        execution_requirements = requirements,
        env = {"LANG": "C.UTF-8"},
    )
    groups = {group: depset([outputs[i + 1]]) for i, group in enumerate(ctx.attr.products)}
    return [DefaultInfo(files = depset(outputs)), OutputGroupInfo(**groups)]

native_runtime = rule(
    implementation = _native_runtime,
    attrs = {
        "system_bwrap": attr.bool(default = False),
        "products": attr.string_dict(default = {"coreclr": "libcoreclr.so", "jit": "libclrjit.so", "host": "corerun"}),
        "driver_assembly": attr.string(default = "Task"),
        "driver": attr.label(providers = [MSBuildLayoutInfo], cfg = "exec", mandatory = True),
        "_worker_pin": attr.label(default = Label("@rules_msbuild//msbuild:debian-trixie.sha256"), allow_single_file = True),
        "sandbox": attr.label(allow_single_file = True),
        "toolchain_archive": attr.label(allow_single_file = True),
        "source_archive": attr.label(allow_single_file = True, mandatory = True),
        "script": attr.label(allow_single_file = True),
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
