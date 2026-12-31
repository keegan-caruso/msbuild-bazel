"""Distribution archive and independent inventory for a declared Linux runtime tree."""

load("//msbuild/private:native_tools.bzl", "NATIVE_TOOLS", "controller_action", "controller_attrs", "controller_labels")

def _runtime_output(ctx):
    inventory = ctx.attr.inventory
    layout = ctx.file.layout
    output = ctx.outputs.out
    controller_action(
        ctx,
        inputs = [layout],
        outputs = [output],
        arguments = ["runtime-inventory" if inventory else "runtime-archive", layout.path, output.path],
        mnemonic = "SourceRuntimeInventory" if inventory else "SourceRuntimeArchive",
        execution_requirements = {"block-network": "1"},
    )
    return [DefaultInfo(files = depset([output]))]

def _runtime_rule(cfg):
    return rule(
        implementation = _runtime_output,
        toolchains = [NATIVE_TOOLS],
        attrs = controller_attrs() | {
            "layout": attr.label(allow_single_file = True, mandatory = True, cfg = cfg),
            "out": attr.output(mandatory = True),
            "inventory": attr.bool(),
        },
    )

_runtime = _runtime_rule("target")
_native_runtime = _runtime_rule("exec")

def runtime_package(name, constraints, controller, native_layout = False, inventory = None):
    """Export :layout on the selected Linux platform.

    Args:
        name: Archive or inventory target.
        constraints: Runtime platform constraints.
        controller: Downloaded SDK repository prefix or bootstrap registration label.
        native_layout: Reuse the execution configuration selected by the native runtime toolchain.
        inventory: Produce a file digest and mode inventory at this path instead of a tarball.
    """
    output = _native_runtime if native_layout else _runtime
    output(
        name = name,
        layout = ":layout",
        inventory = bool(inventory),
        out = inventory or "runtime.tar.gz",
        exec_compatible_with = constraints,
        target_compatible_with = constraints,
        **controller_labels(controller),
    )
