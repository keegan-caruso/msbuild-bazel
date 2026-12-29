"""Distribution archive for a declared Linux runtime tree."""

def runtime_package(name, constraints, native_layout = False):
    """Export :layout on the selected Linux platform.

    Args:
        name: Archive target.
        constraints: Runtime platform constraints.
        native_layout: Reuse the execution configuration selected by the native runtime toolchain.
    """
    native.genrule(
        name = name,
        srcs = [] if native_layout else [":layout"],
        tools = [":layout"] if native_layout else [],
        outs = ["runtime.tar.gz"],
        # pkg_tar 1.4.0 emits tree directories as 0755 even with preserve_mode.
        # Strip write bits from the whole tree, including sandbox directories.
        cmd = "LC_ALL=C tar --dereference --mode=a-w --sort=name --mtime=@0 --owner=0 --group=0 --numeric-owner -I 'gzip -n' -cf \"$@\" -C \"$(execpath :layout)\" .",
        exec_compatible_with = constraints,
        target_compatible_with = constraints,
    )
