"""Bind a declared native compiler tree or extracted sysroot."""

def _native_toolchain(ctx):
    files = ctx.attr.root[DefaultInfo].files
    entries = ctx.files.root
    if len(entries) == 1 and entries[0].is_directory:
        tree = entries[0]
        return [platform_common.ToolchainInfo(root = tree, root_path = tree.path, files = files)]

    # A fetched archive is a set of declared source files, never a host path.
    repo = ctx.attr.root.label.workspace_root
    prefix = repo + "/root"
    if not repo or not entries or any([not f.is_source or not f.path.startswith(prefix + "/") for f in entries]):
        fail("Native toolchain requires a tree artifact or native_toolchain_archive :files")

    # Empty archive directories do not survive filegroup expansion.
    for directory in ["usr", "etc"]:
        if not any([f.path.startswith(prefix + "/" + directory + "/") for f in entries]):
            fail("Native toolchain must declare files in usr and etc")
    return [platform_common.ToolchainInfo(root = None, root_path = prefix, files = files)]

msbuild_native_toolchain = rule(
    implementation = _native_toolchain,
    attrs = {"root": attr.label(cfg = "exec", mandatory = True)},
)
