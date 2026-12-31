"""Native Windows entry points for generated Bash launchers."""

load(":paths.bzl", "quote", "runfile")

SHELL_TOOLCHAIN = Label("@rules_shell//shell:toolchain_type")
LAUNCHER_MAKER_TOOLCHAIN = Label("@bazel_tools//tools/launcher:launcher_maker_toolchain_type")
SHELL_LAUNCHER_TOOLCHAINS = [
    config_common.toolchain_type(SHELL_TOOLCHAIN, mandatory = False),
    config_common.toolchain_type(LAUNCHER_MAKER_TOOLCHAIN, mandatory = False),
]

def shell_launcher_attrs():
    return {
        "_launcher_x64": attr.label(default = Label("@platforms//cpu:x86_64")),
        "_launcher_arm64": attr.label(default = Label("@platforms//cpu:aarch64")),
        "_launcher_linux_constraint": attr.label(default = Label("@platforms//os:linux")),
        "_launcher_osx_constraint": attr.label(default = Label("@platforms//os:osx")),
        "_launcher_windows_constraint": attr.label(default = Label("@platforms//os:windows")),
        "_shell_runfiles_dep": attr.label(default = Label("@rules_shell//shell/runfiles")),
    }

def resolve_host_inputs(host, allow_direct = True):
    """Select either the in-place runfiles host or the staged runtime directory.

    Args:
        host: MSBuildRuntimeInfo provider.
        allow_direct: Whether to prefer runfiles_host when present.

    Returns:
        Struct with direct (or None), input File, and transitive files depset.
    """
    direct = getattr(host, "runfiles_host", None) if allow_direct else None
    return struct(
        direct = direct,
        input = direct.dotnet if direct else host.directory,
        files = direct.files if direct else host.files,
    )

def bash_dotnet_host_prelude(ctx, host_input, direct, entry_point, root_var = "host_root", native_root_var = "native_host_root", exe_var = "dotnet", native_exe_var = None, on_missing = "", export_dotnet_root = True):
    """Emit Bash lines that resolve a declared .NET host and set DOTNET_ROOT.

    Args:
        ctx: Rule context.
        host_input: Host executable (when direct) or runtime directory.
        direct: Truthy when host_input is the executable inside the host root.
        entry_point: Host executable basename or relative path.
        root_var: Shell variable name for the POSIX host root directory.
        native_root_var: Shell variable name for the native host root directory.
        exe_var: Shell variable name for the POSIX host executable path.
        native_exe_var: Optional shell variable name for the native host executable path.
        on_missing: Optional shell fallback appended to resolve_runfile.
        export_dotnet_root: Whether to export DOTNET_ROOT immediately.

    Returns:
        Newline-joined Bash snippet.
    """
    suffix = "%/*" if direct else ""
    lines = [
        "resolve_runfile %s%s" % (quote(runfile(ctx, host_input)), " " + on_missing if on_missing else ""),
        '%s="${RULES_MSBUILD_RESOLVED_RUNFILE%s}"' % (root_var, suffix),
        '%s="${RULES_MSBUILD_NATIVE_RUNFILE%s}"' % (native_root_var, suffix),
        '%s="$%s/"%s' % (exe_var, root_var, quote(entry_point)),
    ]
    if native_exe_var:
        lines.append('%s="$%s/"%s' % (native_exe_var, native_root_var, quote(entry_point)))
    if export_dotnet_root:
        lines.append('export DOTNET_ROOT="$%s" DOTNET_MULTILEVEL_LOOKUP=0' % native_root_var)
    return "\n".join(lines)

def shell_launcher(ctx, script):
    """Return the original script or a Windows PE launcher for its runfile.

    The shell toolchain owns the interpreter and generic launcher template.
    Bazel's launcher-maker toolchain supplies the executable that assembles it.
    Callers include the script in their runfiles alongside the returned executable.

    Args:
        ctx: Rule context with shell launcher attributes and toolchain resolution.
        script: Declared generated Bash script.

    Returns:
        The original script or its declared Windows executable launcher.
    """
    if not ctx.target_platform_has_constraint(ctx.attr._launcher_windows_constraint[platform_common.ConstraintValueInfo]):
        return script
    shell = ctx.toolchains[SHELL_TOOLCHAIN]
    if not shell or not shell.path or not shell.path.lower().endswith(".exe") or not shell.launcher:
        fail("Windows MSBuild launchers require a shell toolchain with Windows Bash and launcher; set BAZEL_SH to bash.exe on Windows or register a target native helper")
    maker = ctx.toolchains[LAUNCHER_MAKER_TOOLCHAIN]
    if not maker:
        fail("Windows MSBuild shell launchers require a launcher-maker toolchain")
    executable = ctx.actions.declare_file(ctx.label.name + ".exe")
    info = ctx.actions.args()
    info.use_param_file("%s", use_always = True)
    info.set_param_file_format("multiline")
    info.add("binary_type=Bash")
    info.add(ctx.workspace_name, format = "workspace_name=%s")

    # Prefer the manifest; Bazel's launcher falls back to RUNFILES_DIR when absent.
    info.add("symlink_runfiles_enabled=0")
    info.add(shell.path, format = "bash_bin_path=%s")
    info.add(runfile(ctx, script), format = "bash_file_rlocationpath=%s")
    ctx.actions.run(
        executable = maker.binary,
        inputs = [shell.launcher],
        outputs = [executable],
        arguments = [shell.launcher.path, info, executable.path],
        toolchain = LAUNCHER_MAKER_TOOLCHAIN,
        mnemonic = "MSBuildShellLauncher",
    )
    return executable

def shell_default_info(ctx, script, files, transitive_files = None, outputs = None, symlinks = {}):
    executable = shell_launcher(ctx, script)
    runfiles = ctx.runfiles(files = [script, executable] + files, transitive_files = transitive_files, symlinks = symlinks)
    return DefaultInfo(
        executable = executable,
        files = outputs,
        runfiles = runfiles.merge(ctx.attr._shell_runfiles_dep[DefaultInfo].default_runfiles),
    )

def write_shell_script(ctx, output, script):
    """Initialize the pinned runfiles library before the generated script body."""
    ctx.actions.write(output, "#!/usr/bin/env bash\n" + runfiles_prelude(ctx) + script.removeprefix("#!/usr/bin/env bash\n"), is_executable = True)

def runfiles_prelude(ctx):
    """Return the runfiles initialization shared by scripts and expanded templates."""
    platform = "windows" if ctx.target_platform_has_constraint(ctx.attr._launcher_windows_constraint[platform_common.ConstraintValueInfo]) else "posix"
    return "readonly rules_msbuild_platform=" + platform + "\n" + _shell_prelude()

def _shell_prelude():
    return """set -uo pipefail
set +e
if [[ -z "${RUNFILES_DIR:-}" && -n "${TEST_SRCDIR:-}" ]]; then export RUNFILES_DIR="$TEST_SRCDIR"; fi
case "$rules_msbuild_platform" in
    windows)
        export MSYS2_ARG_CONV_EXCL='*'
        if [[ -n "${RUNFILES_DIR:-}" ]]; then export RUNFILES_DIR="$(cygpath -au "$RUNFILES_DIR")"; fi
        if [[ -n "${RUNFILES_MANIFEST_FILE:-}" ]]; then export RUNFILES_MANIFEST_FILE="$(cygpath -au "$RUNFILES_MANIFEST_FILE")"; fi
        ;;
esac
# --- begin runfiles.bash initialization v3 (with escaped-manifest support) ---
_f=bazel_tools/tools/bash/runfiles/runfiles.bash
_rules_msbuild_source_directory() {
    [[ "${RUNFILES_MANIFEST_ONLY:-0}" != 1 && -f "$1/$_f" ]] || return 1
    case "$rules_msbuild_platform" in
        windows) export RUNFILES_DIR="$(cygpath -au "$1")" ;;
        *) export RUNFILES_DIR="$1"; [[ "$RUNFILES_DIR" = /* ]] || export RUNFILES_DIR="$PWD/$RUNFILES_DIR" ;;
    esac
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
    case "$rules_msbuild_platform" in
        windows) export RUNFILES_MANIFEST_FILE="$(cygpath -au "$1")" ;;
        *) export RUNFILES_MANIFEST_FILE="$1"; [[ "$RUNFILES_MANIFEST_FILE" = /* ]] || export RUNFILES_MANIFEST_FILE="$PWD/$RUNFILES_MANIFEST_FILE" ;;
    esac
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
    _rules_msbuild_source_manifest "$0.exe.runfiles_manifest" 2>/dev/null ||
    { echo 'msbuild launcher: cannot find the declared runfiles library' >&2; exit 1; }
unset -f _rules_msbuild_source_directory _rules_msbuild_source_manifest; unset _f
# --- end runfiles.bash initialization v3 ---
set -e
# The selected location is already exported. runfiles_export_envvars would
# discover a sibling manifest and silently switch directory lookups to it.
native_path() {
    case "$rules_msbuild_platform" in
        windows) cygpath -am "$1" ;;
        *) printf '%s\\n' "$1" ;;
    esac
}
resolve_runfile() {
    # Preserve trailing newline characters in Unix filenames across command substitution.
    if ! RULES_MSBUILD_RESOLVED_RUNFILE="$(rlocation "$1" '' && printf x)"; then
        echo "msbuild launcher: missing runfile: $1" >&2
        return 1
    fi
    RULES_MSBUILD_RESOLVED_RUNFILE="${RULES_MSBUILD_RESOLVED_RUNFILE%x}"
    RULES_MSBUILD_RESOLVED_RUNFILE="${RULES_MSBUILD_RESOLVED_RUNFILE%$'\\n'}"
    [[ -n "$RULES_MSBUILD_RESOLVED_RUNFILE" ]] || { echo "msbuild launcher: missing runfile: $1" >&2; return 1; }
    case "$rules_msbuild_platform" in
        windows)
            RULES_MSBUILD_NATIVE_RUNFILE="$(cygpath -am "$RULES_MSBUILD_RESOLVED_RUNFILE")"
            RULES_MSBUILD_RESOLVED_RUNFILE="$(cygpath -au "$RULES_MSBUILD_RESOLVED_RUNFILE")"
            ;;
        *)
            [[ "$RULES_MSBUILD_RESOLVED_RUNFILE" = /* ]] || RULES_MSBUILD_RESOLVED_RUNFILE="$PWD/$RULES_MSBUILD_RESOLVED_RUNFILE"
            RULES_MSBUILD_NATIVE_RUNFILE="$RULES_MSBUILD_RESOLVED_RUNFILE"
            ;;
    esac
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
case "$rules_msbuild_platform" in windows) runfiles_context="$(native_path "$runfiles_context")" ;; esac
"""
