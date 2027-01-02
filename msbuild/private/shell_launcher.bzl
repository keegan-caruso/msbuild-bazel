"""Bash launchers for POSIX targets and their shell integration probes."""

load(":paths.bzl", "quote", "runfile")

visibility(["//msbuild", "//msbuild/testing"])

SHELL_TOOLCHAIN = Label("@rules_shell//shell:toolchain_type")

def shell_launcher_attrs():
    return {
        "_launcher_x64": attr.label(default = Label("@platforms//cpu:x86_64")),
        "_launcher_arm64": attr.label(default = Label("@platforms//cpu:aarch64")),
        "_launcher_linux_constraint": attr.label(default = Label("@platforms//os:linux")),
        "_launcher_osx_constraint": attr.label(default = Label("@platforms//os:osx")),
        "_launcher_windows_constraint": attr.label(default = Label("@platforms//os:windows")),
        "_shell_runfiles_dep": attr.label(default = Label("@rules_shell//shell/runfiles")),
    }

def resolve_host_inputs(host):
    """Select either the in-place runfiles host or the staged runtime directory.

    Args:
        host: MSBuildRuntimeInfo provider.

    Returns:
        Struct with direct (or None), input File, and transitive files depset.
    """
    direct = host.runfiles_host
    return struct(
        direct = direct,
        input = direct.dotnet if direct else host.directory,
        files = direct.files if direct else host.files,
    )

def bash_dotnet_host_prelude(ctx, host_input, direct, entry_point, exe_var = "dotnet", on_missing = "", export_dotnet_root = True):
    """Emit Bash lines that resolve a declared .NET host and set DOTNET_ROOT.

    Args:
        ctx: Rule context.
        host_input: Host executable (when direct) or runtime directory.
        direct: Truthy when host_input is the executable inside the host root.
        entry_point: Host executable basename or relative path.
        exe_var: Shell variable name for the POSIX host executable path.
        on_missing: Optional shell fallback appended to resolve_runfile.
        export_dotnet_root: Whether to export DOTNET_ROOT immediately.

    Returns:
        Newline-joined Bash snippet.
    """
    suffix = "%/*" if direct else ""
    lines = [
        "resolve_runfile %s%s" % (quote(runfile(ctx, host_input)), " " + on_missing if on_missing else ""),
        'host_root="${RULES_MSBUILD_RESOLVED_RUNFILE%s}"' % suffix,
        '%s="$host_root/"%s' % (exe_var, quote(entry_point)),
    ]
    if export_dotnet_root:
        lines.append('export DOTNET_ROOT="$host_root" DOTNET_MULTILEVEL_LOOKUP=0')
    return "\n".join(lines)

def shell_default_info(ctx, script, files, transitive_files = None, outputs = None, symlinks = {}):
    runfiles = ctx.runfiles(files = [script] + files, transitive_files = transitive_files, symlinks = symlinks)
    return DefaultInfo(
        executable = script,
        files = outputs,
        runfiles = runfiles.merge(ctx.attr._shell_runfiles_dep[DefaultInfo].default_runfiles),
    )

def write_shell_script(ctx, output, script):
    """Initialize the pinned runfiles library before the generated script body."""
    ctx.actions.write(output, "#!/usr/bin/env bash\n" + runfiles_prelude() + script.removeprefix("#!/usr/bin/env bash\n"), is_executable = True)

def runfiles_prelude():
    """Return the runfiles initialization shared by scripts and expanded templates."""
    return """set -uo pipefail
set +e
if [[ -z "${RUNFILES_DIR:-}" && -n "${TEST_SRCDIR:-}" ]]; then export RUNFILES_DIR="$TEST_SRCDIR"; fi
# --- begin runfiles.bash initialization v3 (with escaped-manifest support) ---
_f=bazel_tools/tools/bash/runfiles/runfiles.bash
_rules_msbuild_source_directory() {
    [[ "${RUNFILES_MANIFEST_ONLY:-0}" != 1 && -f "$1/$_f" ]] || return 1
    export RUNFILES_DIR="$1"; [[ "$RUNFILES_DIR" = /* ]] || export RUNFILES_DIR="$PWD/$RUNFILES_DIR"
    unset RUNFILES_MANIFEST_FILE
    source "$RUNFILES_DIR/$_f"
}
_rules_msbuild_source_manifest() {
    [[ -f "$1" ]] || return 1
    local row value
    row="$(grep -sm1 -E "^ ?$_f " "$1")" || return 1
    if [[ "$row" == " "* ]]; then
        value="${row#" $_f "}"
        value="${value//\\\\s/ }"; value="${value//\\\\n/$'\\n'}"; value="${value//\\\\b/\\\\}"
    else
        value="${row#"$_f "}"
    fi
    [[ -f "$value" ]] || return 1
    export RUNFILES_MANIFEST_FILE="$1"; [[ "$RUNFILES_MANIFEST_FILE" = /* ]] || export RUNFILES_MANIFEST_FILE="$PWD/$RUNFILES_MANIFEST_FILE"
    unset RUNFILES_DIR
    export RUNFILES_MANIFEST_ONLY=1
    source "$value"
}
_rules_msbuild_source_manifest "${RUNFILES_MANIFEST_FILE:-/dev/null}" 2>/dev/null ||
    _rules_msbuild_source_directory "${RUNFILES_DIR:-/dev/null}" 2>/dev/null ||
    _rules_msbuild_source_manifest "${RUNFILES_DIR:-/dev/null}/MANIFEST" 2>/dev/null ||
    _rules_msbuild_source_directory "$0.runfiles" 2>/dev/null ||
    _rules_msbuild_source_manifest "$0.runfiles/MANIFEST" 2>/dev/null ||
    _rules_msbuild_source_manifest "$0.runfiles_manifest" 2>/dev/null ||
    { echo 'msbuild launcher: cannot find the declared runfiles library' >&2; exit 1; }
unset -f _rules_msbuild_source_directory _rules_msbuild_source_manifest; unset _f
# --- end runfiles.bash initialization v3 ---
set -e
# The selected location is already exported. runfiles_export_envvars would
# discover a sibling manifest and silently switch directory lookups to it.
resolve_runfile() {
    # Preserve trailing newline characters in Unix filenames across command substitution.
    if ! RULES_MSBUILD_RESOLVED_RUNFILE="$(rlocation "$1" '' && printf x)"; then
        echo "msbuild launcher: missing runfile: $1" >&2
        return 1
    fi
    RULES_MSBUILD_RESOLVED_RUNFILE="${RULES_MSBUILD_RESOLVED_RUNFILE%x}"
    RULES_MSBUILD_RESOLVED_RUNFILE="${RULES_MSBUILD_RESOLVED_RUNFILE%$'\\n'}"
    [[ -n "$RULES_MSBUILD_RESOLVED_RUNFILE" ]] || { echo "msbuild launcher: missing runfile: $1" >&2; return 1; }
    [[ "$RULES_MSBUILD_RESOLVED_RUNFILE" = /* ]] || RULES_MSBUILD_RESOLVED_RUNFILE="$PWD/$RULES_MSBUILD_RESOLVED_RUNFILE"
}
if [[ "${RUNFILES_MANIFEST_ONLY:-0}" = 1 && -f "${RUNFILES_MANIFEST_FILE:-/dev/null}" ]]; then
    runfiles_context="$RUNFILES_MANIFEST_FILE"
elif [[ -d "${RUNFILES_DIR:-/dev/null}" ]]; then
    runfiles_context="$RUNFILES_DIR"
elif [[ -f "${RUNFILES_MANIFEST_FILE:-/dev/null}" ]]; then
    runfiles_context="$RUNFILES_MANIFEST_FILE"
else
    echo 'msbuild launcher: missing runfiles directory or manifest' >&2
    exit 1
fi
"""
