"""Native runtime and SDK builds on the pinned Linux worker."""

load("@rules_msbuild//msbuild/private:shell_launcher.bzl", "SHELL_TOOLCHAIN")
load("@rules_msbuild//msbuild/source_native:worker.bzl", "worker_constraints")

def worker_attrs():
    """Declare the shared worker script and the Debian manifest digest."""
    return {
        "_worker": attr.label(default = Label("@rules_msbuild//msbuild/source_native:build.sh"), allow_single_file = True),
        "_worker_pin": attr.label(default = Label("@rules_msbuild//msbuild/source_native:debian-trixie.sha256"), allow_single_file = True),
    }

def _worker_args(ctx, sources, report, mode, entry):
    args = ctx.actions.args()
    args.add_all([ctx.file._worker, ctx.file._worker_pin, "/etc/rules-msbuild-toolchain.json", sources, report, mode, entry])
    return args

def runtime_worker_action(ctx, report, outputs):
    """Run the standalone runtime recipe from the declared worker inputs.

    Args:
        ctx: Runtime producer rule context.
        report: Output runtime tar.
        outputs: Named native product files.
    """
    args = _worker_args(ctx, ctx.file.source_archive, report, "runtime", ctx.file.script)
    _run_worker(
        ctx,
        args,
        report,
        outputs,
        inputs = [ctx.file.source_archive, ctx.file.script],
        mnemonic = "RuntimeNative",
        message = "Building native runtime %{label}",
    )

def sdk_worker_action(ctx, report, outputs, mnemonic, message, *, stage, source_parts, previous, scratch_key = "vmr"):
    """Run the SDK recipe bundled with the VMR and its required bootstrap.

    Args:
        ctx: SDK producer rule context.
        report: Output evidence tar.
        outputs: Declared product files and directories.
        mnemonic: Action name.
        message: Progress message.
        stage: SDK stage descriptor, or None for a full build.
        source_parts: Additional signed source archives for this invocation.
        previous: SDK trees needed by the stage.
        scratch_key: Stable directory suffix for SDK stages sharing a worker.
    """
    args = _worker_args(ctx, ctx.file.sources, report, "sdk", ctx.file.bootstrap)
    inputs = [ctx.file.sources, ctx.file.bootstrap] + source_parts
    args.add_all(source_parts, before_each = "--source-part")
    if stage:
        inputs += [stage.script] + previous
        args.add("--stage", stage.script)
        args.add(stage.component)
        args.add_all(previous, before_each = "--input", expand_directories = False)
    elif previous:
        fail("SDK component inputs require a stage")
    _run_worker(
        ctx,
        args,
        report,
        outputs,
        inputs = inputs,
        mnemonic = mnemonic,
        message = message,
        tools = [ctx.file._scratch],
        env = {"TMPDIR": "/tmp", "RULES_MSBUILD_SDK_SCRATCH": scratch_key},
    )

def _run_worker(ctx, args, report, outputs, *, inputs, mnemonic, message, tools = [], env = {}):
    args.add_all(outputs, expand_directories = False)
    ctx.actions.run_shell(
        command = 'exec /bin/bash "$@"',
        arguments = [args],
        tools = [ctx.file._worker] + tools,
        inputs = [ctx.file._worker_pin] + inputs,
        outputs = outputs + [report],
        toolchain = SHELL_TOOLCHAIN,
        mnemonic = mnemonic,
        progress_message = message,
        execution_requirements = {"block-network": "1"},
        env = {"PATH": "/usr/bin:/bin", "LANG": "C.UTF-8", "TZ": "UTC"} | env,
    )

def _native_runtime(ctx):
    names = ["runtime.tar"] + ctx.attr.products.values()
    if not ctx.attr.products or len(names) != len({name: True for name in names}) or any(["/" in name or name in ["", ".", ".."] for name in names]):
        fail("Native product names must be unique file names")
    outputs = [ctx.actions.declare_file(ctx.label.name + ".generated/" + name) for name in names]
    runtime_worker_action(ctx, outputs[0], outputs[1:])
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
