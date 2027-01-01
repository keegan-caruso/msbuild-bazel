"""Distribution archive and independent inventory for a declared Linux runtime tree."""

load("//msbuild/private:source_tools.bzl", "controller_action", "controller_attrs", "controller_labels")

def _runtime_output(ctx, command, mnemonic):
    layout = ctx.file.layout
    output = ctx.outputs.out
    controller_action(
        ctx,
        inputs = [layout],
        outputs = [output],
        arguments = [command, layout.path, output.path],
        mnemonic = mnemonic,
        execution_requirements = {"block-network": "1"},
    )
    return [DefaultInfo(files = depset([output]))]

def _archive(ctx):
    return _runtime_output(ctx, "runtime-archive", "SourceRuntimeArchive")

def _inventory(ctx):
    return _runtime_output(ctx, "runtime-inventory", "SourceRuntimeInventory")

def _runtime_rule(implementation, cfg):
    return rule(
        implementation = implementation,
        attrs = controller_attrs() | {
            "layout": attr.label(allow_single_file = True, mandatory = True, cfg = cfg),
            "out": attr.output(mandatory = True),
        },
    )

_runtime_archive = _runtime_rule(_archive, "target")
_native_archive = _runtime_rule(_archive, "exec")
_runtime_inventory = _runtime_rule(_inventory, "target")

def _export(output, name, constraints, controller, out):
    output(
        name = name,
        layout = ":layout",
        out = out,
        exec_compatible_with = constraints,
        target_compatible_with = constraints,
        **controller_labels(controller),
    )

def runtime_archive(name, constraints, controller, native_layout = False):
    """Archive :layout on the selected Linux platform.

    Args:
        name: Archive target.
        constraints: Runtime platform constraints.
        controller: Downloaded SDK repository prefix or bootstrap registration label.
        native_layout: Reuse the execution configuration selected by the native runtime toolchain.
    """
    _export(_native_archive if native_layout else _runtime_archive, name, constraints, controller, "runtime.tar.gz")

def runtime_inventory(name, constraints, controller, out):
    """Produce a file digest and mode inventory of :layout.

    Args:
        name: Inventory target.
        constraints: Runtime platform constraints.
        controller: Bootstrap registration label.
        out: Inventory file.
    """
    _export(_runtime_inventory, name, constraints, controller, out)
