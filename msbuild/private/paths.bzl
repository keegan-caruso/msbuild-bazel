"""Logical paths, runfiles and request serialization."""

TOOLCHAIN = Label("//msbuild:toolchain_type")
RUNTIME_TOOLCHAIN = Label("//msbuild:runtime_toolchain_type")
NATIVE_TOOLCHAIN = Label("//msbuild:native_toolchain_type")

def quote(value):
    return "'" + value.replace("'", "'\"'\"'") + "'"

def runfile(ctx, file):
    if file.short_path.startswith("../"):
        return file.short_path[3:]
    return ctx.workspace_name + "/" + file.short_path

def safe_relative_path(path):
    """Return True when path is a clean workspace-relative POSIX path."""
    return (
        bool(path) and
        not path.startswith("/") and
        "\\" not in path and
        "\n" not in path and
        "\r" not in path and
        not any([part in ["", ".", ".."] for part in path.split("/")])
    )

def require_safe_relative_path(path, message):
    """Validate a clean workspace-relative POSIX path and return it."""
    if not safe_relative_path(path):
        fail(message + ": " + path)
    return path
