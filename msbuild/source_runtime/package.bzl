"""Distribution archive for a declared Linux runtime tree."""

def runtime_package(name, constraints):
    """Export :layout on the selected Linux platform."""
    native.genrule(
        name = name,
        srcs = [":layout"],
        outs = ["runtime.tar.gz"],
        cmd = "tar --dereference --sort=name --mtime=@0 --owner=0 --group=0 --numeric-owner -czf $@ -C $(location :layout) .",
        exec_compatible_with = constraints,
        target_compatible_with = constraints,
    )
