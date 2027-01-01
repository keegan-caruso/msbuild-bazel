"""Native runtime and SDK builds on the pinned Linux worker."""

load("@rules_msbuild//msbuild/private:shell_launcher.bzl", "SHELL_TOOLCHAIN")
load("@rules_msbuild//msbuild/source_native:worker.bzl", "worker_constraints")

def worker_attrs():
    """Declare the shared worker script and the Debian manifest digest."""
    return {
        "_worker": attr.label(default = Label("@rules_msbuild//msbuild/source_native:build.sh"), allow_single_file = True),
        "_scratch": attr.label(default = Label("@rules_msbuild//msbuild/source_native:scratch.sh"), allow_single_file = True),
        "_worker_pin": attr.label(default = Label("@rules_msbuild//msbuild:debian-trixie.sha256"), allow_single_file = True),
    }

def worker_action(ctx, sources, report, outputs, mnemonic, message, *, bootstrap = None, stage = None, source_parts = [], previous = [], scratch_key = "vmr"):
    """Run a runtime recipe or the SDK recipe bundled with the VMR.

    Args:
        ctx: Producer rule context.
        sources: Prepared source tar.
        report: Output tar.
        outputs: Declared product files and directories.
        mnemonic: Action name.
        message: Progress message.
        bootstrap: SDK bootstrap tar for VMR actions.
        stage: SDK stage with its script and component name.
        source_parts: Additional signed source archives for this invocation.
        previous: SDK trees needed by the stage.
        scratch_key: Stable directory suffix for SDK stages sharing a worker.
    """
    entry = bootstrap or ctx.file.script
    inputs = [ctx.file._worker_pin, sources, entry]
    args = ctx.actions.args()
    args.add_all([ctx.file._worker, ctx.file._worker_pin, "/etc/rules-msbuild-toolchain.json", sources, report, "sdk" if bootstrap else "runtime", entry])
    if source_parts:
        inputs += source_parts
        args.add_all(source_parts, before_each = "--source-part")
    if stage:
        inputs += [stage.script] + previous
        args.add("--stage", stage.script)
        args.add(stage.component)
        args.add_all(previous, before_each = "--input", expand_directories = False)
    args.add_all(outputs, expand_directories = False)
    env = {"PATH": "/usr/bin:/bin", "LANG": "C.UTF-8", "TZ": "UTC"}
    if bootstrap:
        env.update({"TMPDIR": "/tmp", "RULES_MSBUILD_SDK_SCRATCH": scratch_key})
    ctx.actions.run_shell(
        command = 'exec /bin/bash "$@"',
        arguments = [args],
        tools = [ctx.file._worker] + ([ctx.file._scratch] if bootstrap else []),
        inputs = inputs,
        outputs = outputs + [report],
        toolchain = SHELL_TOOLCHAIN,
        mnemonic = mnemonic,
        progress_message = message,
        execution_requirements = {"block-network": "1"},
        env = env,
    )

def _native_runtime(ctx):
    names = ["runtime.tar"] + ctx.attr.products.values()
    if not ctx.attr.products or len(names) != len({name: True for name in names}) or any(["/" in name or name in ["", ".", ".."] for name in names]):
        fail("Native product names must be unique file names")
    outputs = [ctx.actions.declare_file(ctx.label.name + ".generated/" + name) for name in names]
    worker_action(ctx, ctx.file.source_archive, outputs[0], outputs[1:], "RuntimeNative", "Building native runtime %{label}")
    groups = {group: depset([outputs[i + 1]]) for i, group in enumerate(ctx.attr.products)}
    return [DefaultInfo(files = depset(outputs)), OutputGroupInfo(**groups)]

_runtime = rule(
    implementation = _native_runtime,
    attrs = {
        "products": attr.string_dict(default = {"coreclr": "libcoreclr.so", "jit": "libclrjit.so", "host": "corerun"}),
        "source_archive": attr.label(allow_single_file = True, mandatory = True),
        "script": attr.label(allow_single_file = True, mandatory = True),
    } | worker_attrs(),
    toolchains = [SHELL_TOOLCHAIN],
)

def native_runtime(name, rid = "linux-arm64", **kwargs):
    """Build native products on the matching Debian worker.

    Args:
        name: Native action target.
        rid: Linux runtime identifier for the native build script.
        **kwargs: Source archive, script, products and standard rule attributes.
    """
    _runtime(
        name = name,
        exec_compatible_with = worker_constraints("native_runtime", rid),
        **kwargs,
    )
