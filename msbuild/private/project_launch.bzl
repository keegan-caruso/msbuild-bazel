"""Create launchers for explicit executable and test projects."""

load(":native_tools.bzl", "target_native_tools", "unified_native_tools", "windows_launcher", "windows_tools")
load(":paths.bzl", "safe_relative_path", _RUNTIME_TOOLCHAIN = "RUNTIME_TOOLCHAIN", _quote = "quote", _runfile = "runfile")
load(":providers.bzl", "MSBuildRuntimeInfo", "MSBuildTestToolInfo")
load(":shell_launcher.bzl", "bash_dotnet_host_prelude", "resolve_host_inputs", "shell_launcher", "shell_runfiles", "write_shell_script")

def _split_layout_entries(ctx, runtime, split_inputs):
    if split_inputs == None:
        return None, [runtime]
    layout_entries = []
    runtime_files = []
    seen = {}
    for file, destination, index in split_inputs:
        entry = {"source": _runfile(ctx, file), "path": destination, "directory": file.is_directory}
        if index:
            entry["copies"] = _runfile(ctx, index)
            if index not in seen:
                seen[index] = True
                runtime_files.append(index)
        if file not in seen:
            seen[file] = True
            runtime_files.append(file)
        layout_entries.append(entry)
    return layout_entries, runtime_files

def _host_request(ctx, host, direct = None):
    request = {"directory": "" if direct else _runfile(ctx, host.directory), "entryPoint": host.entry_point, "launchMode": host.launch_mode, "runtimeIdentifier": host.runtime_identifier, "version": host.version, "environment": host.environment}
    if direct:
        request["entryFile"] = _runfile(ctx, direct.dotnet)
    return request

def _runtime_host(ctx):
    host = ctx.attr.runtime_host[MSBuildRuntimeInfo] if ctx.attr.runtime_host else None
    if host == None and ctx.toolchains[_RUNTIME_TOOLCHAIN] != None:
        host = ctx.toolchains[_RUNTIME_TOOLCHAIN].runtime
    if host == None:
        fail("No SDK runtime matches the target platform; declare a compatible SDK platform or runtime_host")
    return host

def _adapter_host(ctx, host):
    toolchain = ctx.toolchains[_RUNTIME_TOOLCHAIN]
    if toolchain != None and toolchain.runtime.launch_mode == "dotnet":
        return toolchain.runtime
    if host.launch_mode == "dotnet":
        return host
    fail("MTP/VSTest requires a target-compatible dotnet runtime toolchain or runtime_host to run the test adapter")

_WRITABLE_OPTIONS = ["test_settings", "test_settings_output", "test_filter_argument", "allow_empty_tests", "test_diagnostics", "test_output_dirs", "test_working_directory", "test_runner", "test_adapters"]

def supports_runfiles(ctx, test):
    """Check the selected host and executable test requirements.

    Args:
        ctx: Launcher rule context.
        test: Whether to check test settings.

    Returns:
        True when no writable or custom test layout is required.
    """
    if ctx.target_platform_has_constraint(ctx.attr._launcher_windows_constraint[platform_common.ConstraintValueInfo]):
        return False
    if test and (ctx.attr.test_protocol != "executable" or ctx.attr.expected_exit_code != 0 or
                 any([getattr(ctx.attr, name) for name in _WRITABLE_OPTIONS])):
        return False
    host = _runtime_host(ctx)
    return host.launch_mode == "dotnet" and not host.environment

def create_executable_launcher(ctx, assembly, runtime, runtime_data, test, app_files = None, split_inputs = None):
    """Run executable outputs using only their declared runtime host.

    Args:
        ctx: Project rule context.
        assembly: Entry assembly filename.
        runtime: Application output tree, or None when split_inputs or app_files is supplied.
        runtime_data: Runtime data file destinations.
        test: Whether to apply executable test options.
        app_files: Optional read-only runtime files keyed by app-relative path.
        split_inputs: Optional split (file, destination, copy_index) tuples to bypass MSBuildGraphRuntime.

    Returns:
        Executable and optional test environment providers.
    """
    host = _runtime_host(ctx)
    if app_files and (host.launch_mode != "dotnet" or host.environment):
        fail("native_runfiles requires a dotnet host without custom environment")
    if app_files and test:
        if ctx.attr.expected_exit_code != 0:
            fail("native_runfiles requires expected_exit_code = 0")
        for attribute in _WRITABLE_OPTIONS:
            if getattr(ctx.attr, attribute):
                fail("native_runfiles does not support " + attribute)
    if test and (ctx.attr.test_settings or ctx.attr.test_settings_output):
        fail("Executable test filtering/settings is not supported")
    for path in [row.destination for row in runtime_data.to_list()] + (ctx.attr.test_output_dirs if test else []):
        if not safe_relative_path(path):
            fail("Runtime destinations must be safe relative paths: " + path)
    win_tools = windows_tools(ctx)
    if win_tools:
        host_inputs = resolve_host_inputs(host, allow_direct = unified_native_tools(ctx))
        layout_entries, runtime_files = _split_layout_entries(ctx, runtime, split_inputs)
        request = ctx.actions.declare_file(ctx.label.name + ".launch.json")
        request_data = {
            "runtimeHost": _host_request(ctx, host, direct = host_inputs.direct),
            "entry": "" if split_inputs != None else _runfile(ctx, runtime),
            "assembly": assembly.removesuffix(".dll"),
            "testOptions": {
                "protocol": "executable" if test else "application",
                "outputDirectories": ctx.attr.test_output_dirs if test else [],
                "workingDirectory": (ctx.attr.test_working_directory or None) if test else None,
                "expectedExitCode": ctx.attr.expected_exit_code if test else 0,
            },
            "data": [{"source": _runfile(ctx, row.file), "path": row.destination} for row in runtime_data.to_list()],
        }
        if layout_entries != None:
            request_data["runtimeLayout"] = layout_entries
        ctx.actions.write(request, json.encode(request_data))
        return windows_launcher(ctx, win_tools, request, runtime_files + [host_inputs.input] + [row.file for row in runtime_data.to_list()], host_inputs.files, tool = "artifact_tools", outputs = depset(runtime_files), environment = ctx.attr.env if test else {})
    if split_inputs != None:
        fail("Split executable inputs require a compatible Windows native launcher")
    launcher = ctx.actions.declare_file(ctx.label.name)
    setup = ["resolve_runfile " + _quote(_runfile(ctx, row.file)) + "; copy_input \"$RULES_MSBUILD_RESOLVED_RUNFILE\" \"$temporary/\"" + _quote(row.destination) for row in runtime_data.to_list()]
    outputs = ["output_directory " + _quote(path) for path in ctx.attr.test_output_dirs] if test else []
    collection = ["copy_output " + _quote(path) + " || copy_status=1" for path in ctx.attr.test_output_dirs] if test else []
    owned_environment = ["CORE_ROOT", "DOTNET_ROOT", "DOTNET_HOST_PATH", "DOTNET_MULTILEVEL_LOOKUP"] + ["DOTNET_ROOT_" + architecture for architecture in ["X64", "X86", "ARM", "ARM64"]]
    host_environment = " ".join([_quote(name + "=" + value) for name, value in host.environment.items() if name not in owned_environment])

    # Resolve the executable itself directly from the declared SDK when available
    # to avoid copying host/shared via DotnetSdkRuntime.
    host_inputs = resolve_host_inputs(host)
    if app_files:
        setup = ['cd -- "$runtime"']
        resolve = """resolve_runfile %s
input="${RULES_MSBUILD_RESOLVED_RUNFILE%%/*}" """ % _quote(_runfile(ctx, app_files[assembly]))
    else:
        resolve = """resolve_runfile %s
input="$RULES_MSBUILD_RESOLVED_RUNFILE" """ % _quote(_runfile(ctx, runtime))
    script = """#!/usr/bin/env bash
set -euo pipefail
fail() { echo "msbuild launcher: $*" >&2; exit 1; }
%s
%s
temporary=''
child=''
private_group=0
output=''
copy_output() {
  local source="$temporary/$1" target="$output/files/$1"
  [[ -d "$source" ]] || return 0
  mkdir -p -- "$target" && cp -R -- "$source/." "$target/"
}
kill_tree() {
  local descendant
  for descendant in $(ps -axo pid=,ppid= | awk -v parent="$1" '$2 == parent { print $1 }'); do
    kill_tree "$descendant"
  done
  kill -KILL "$1" 2>/dev/null || true
}
kill_windows_tree() {
  local native_pid system
  native_pid="$(ps -p "$1" | awk -v owned="$1" 'NR == 1 { for (i = 1; i <= NF; i++) if ($i == "WINPID") column = i } NR > 1 && $1 == owned && column { print $column }' || true)"
  case "$native_pid" in ''|*[!0-9]*) return 1 ;; esac
  system="${SYSTEMROOT:-${SystemRoot:-${WINDIR:-${windir:-}}}}"
  [[ -n "$system" ]] || return 1
  system="$(cygpath -au "$system")"
  "$system/System32/taskkill.exe" /F /T /PID "$native_pid" >/dev/null
}
cleanup() {
  local copy_status=0 kill_status=0
  if [[ -n "$child" ]]; then
    case "$rules_msbuild_platform" in
      windows)
        if kill_windows_tree "$child"; then
          wait "$child" 2>/dev/null || true
        else
          kill_status=1
          kill -KILL "$child" 2>/dev/null || true
        fi
        ;;
      *)
        if [[ "$private_group" = 1 ]]; then
          kill -KILL -- "-$child" 2>/dev/null || true
        else
          kill_tree "$child"
        fi
        ;;
    esac
  fi
  if [[ -n "$temporary" ]]; then
    case "$rules_msbuild_platform" in
      windows)
        if [[ -n "$output" ]]; then
%s
        fi
        ;;
    esac
    rm -rf -- "$temporary"
  fi
  [[ "$kill_status" = 0 ]] || fail 'Failed to terminate the owned Windows process tree'
  [[ "$copy_status" = 0 ]] || fail 'Failed to collect test output directories'
}
trap cleanup EXIT
cancel() {
  trap '' TERM INT
  # A non-interactive POSIX child owns a separate process group. Give it a
  # bounded chance to shut down before EXIT cleans up any surviving members.
  if [[ "$rules_msbuild_platform" = posix && "$private_group" = 1 && -n "$child" ]]; then
    kill -"$2" -- "-$child" 2>/dev/null || true
    local attempt
    for ((attempt=0; attempt<40; attempt++)); do
      kill -0 -- "-$child" 2>/dev/null || break
      sleep 0.05
    done
  fi
  exit "$1"
}
trap 'cancel 143 TERM' TERM
trap 'cancel 130 INT' INT
copy_input() {
  mkdir -p -- "$(dirname -- "$2")"
  if [[ -e "$2" || -L "$2" ]]; then
    [[ -f "$2" ]] && cmp -s -- "$1" "$2" || fail "Conflicting runtime/input destination: $2"
  else
    cp -pL -- "$1" "$2"
    chmod u+w "$2"
  fi
}
output_directory() {
  local link="$temporary/$1" target="$output/files/$1"
  [[ ! -e "$link" && ! -L "$link" ]] || fail "Test output directory collides with a runtime input: $1"
  mkdir -p -- "$target" "$(dirname -- "$link")"
  case "$rules_msbuild_platform" in
    windows) mkdir -p -- "$link" ;;
    *) ln -s -- "$target" "$link" ;;
  esac
}
is_test=%s
readonly=%s
if [[ "$is_test" = 1 ]]; then
  [[ -z "${TESTBRIDGE_TEST_ONLY:-}" ]] || fail 'Executable test filtering/settings is not supported'
  case "${TEST_TOTAL_SHARDS:-0}" in 0|1) ;; *) fail 'test sharding is not supported' ;; esac
  case "${TEST_SHARD_INDEX:-0}" in 0) ;; *) fail 'test sharding is not supported' ;; esac
fi
[[ -x "$host" ]] || fail 'declared runtime host is missing or not executable'
[[ -f "$input/"%s ]] || fail 'declared entry assembly is missing'
if [[ "$readonly" = 1 ]]; then
  runtime="$input"
else
  temporary=$(mktemp -d "${TEST_TMPDIR:-${TMPDIR:-/tmp}}/msbuild-run-XXXXXXXX")
  runtime="$temporary/"%s
  mkdir -p -- "$runtime"
  cp -pRL "$input/." "$runtime/"
  chmod -R u+w "$runtime"
fi
%s
native_runtime="$runtime"
case "$rules_msbuild_platform" in windows) native_runtime="$(native_path "$runtime")" ;; esac
unset CORE_ROOT
%s
export DOTNET_ROOT="$native_host_root" DOTNET_HOST_PATH="$native_host" DOTNET_MULTILEVEL_LOOKUP=0
export DOTNET_ROOT_X64="$DOTNET_ROOT" DOTNET_ROOT_X86="$DOTNET_ROOT"
export DOTNET_ROOT_ARM="$DOTNET_ROOT" DOTNET_ROOT_ARM64="$DOTNET_ROOT"
if [[ "$is_test" = 1 && "$readonly" != 1 ]]; then
  output="${TEST_UNDECLARED_OUTPUTS_DIR:-$temporary/test-results}"
  case "$rules_msbuild_platform" in windows) output="$(cygpath -au "$output")" ;; esac
  [[ "$output" = /* ]] || output="$PWD/$output"
  mkdir -p -- "$output"
%s
fi
launch=(env %s "$host" "$native_runtime/"%s "$@")
if [[ "$readonly" = 1 ]]; then exec "${launch[@]}"; fi
cd -- "$runtime"
# Keep terminal readers in the inherited foreground process group. Other
# launches own a group so cancellation also reaches descendants directly.
if [[ -t 0 ]]; then set +m; else set -m; private_group=1; fi
"${launch[@]}" <&0 &
child=$!
set +e
wait "$child"
status=$?
child=''
set -e
if [[ "$is_test" = 1 ]]; then
  if [[ "$status" = %s ]]; then exit 0; fi
  echo "Expected exit code %s, received $status" >&2
  [[ "$status" != 0 ]] || status=1
fi
exit "$status"
""" % (
        bash_dotnet_host_prelude(
            ctx,
            host_inputs.input,
            host_inputs.direct,
            host.entry_point,
            exe_var = "host",
            native_exe_var = "native_host",
            on_missing = "|| fail 'declared runtime host is missing or not executable'",
            export_dotnet_root = False,
        ),
        resolve,
        "\n".join(collection) or ":",
        "1" if test else "0",
        "1" if app_files else "0",
        _quote(assembly),
        _quote(ctx.attr.test_working_directory if test else ""),
        "\n".join(setup),
        'export CORE_ROOT="$native_host_root"' if host.launch_mode == "corerun" else "",
        "\n".join(outputs),
        host_environment,
        _quote(assembly),
        ctx.attr.expected_exit_code if test else 0,
        ctx.attr.expected_exit_code if test else 0,
    )
    write_shell_script(ctx, launcher, script)
    if app_files:
        runfiles = shell_runfiles(ctx, files = [launcher, host_inputs.input] + app_files.values(), transitive_files = host_inputs.files)
    else:
        runfiles = shell_runfiles(ctx, files = [launcher, runtime, host_inputs.input] + [row.file for row in runtime_data.to_list()], transitive_files = host_inputs.files)
    return ([RunEnvironmentInfo(environment = ctx.attr.env)] if test else []) + [DefaultInfo(
        executable = shell_launcher(ctx, launcher),
        files = depset(app_files.values() if app_files else [runtime]),
        runfiles = runfiles,
    )]

def create_test_protocol_launcher(ctx, tc, name, runtime, runtime_data, coverage_sources = {}, split_inputs = None):
    """Return the managed MTP/VSTest adapter and test environment.

    Args:
        ctx: Project rule context.
        tc: MSBuild toolchain.
        name: Assembly name.
        runtime: Compiled runtime output tree, or None when split_inputs is supplied.
        runtime_data: Transitive data files.
        coverage_sources: Declared workspace source paths mapped to Bazel paths.
        split_inputs: Optional split (file, destination, copy_index) tuples to bypass MSBuildGraphRuntime.

    Returns:
        The executable DefaultInfo and RunEnvironmentInfo providers.
    """
    if ctx.attr.test_protocol not in ["mtp", "vstest"]:
        fail("Managed test adapter requires the mtp or vstest protocol")
    test_tools = ([ctx.attr.test_runner] if ctx.attr.test_runner else []) + ctx.attr.test_adapters + ([ctx.attr.test_coverage_collector] if ctx.attr.test_coverage_collector else [])
    runner = None
    runner_files = [tool[MSBuildTestToolInfo].files for tool in test_tools]
    if ctx.attr.test_runner:
        def_tool = ctx.attr.test_runner[MSBuildTestToolInfo]
        runner = _runfile(ctx, def_tool.directory) + "/" + def_tool.path
    elif ctx.attr.test_sdk_runner:
        runner = _runfile(ctx, tc.dotnet).rsplit("/", 1)[0] + "/sdk/" + tc.sdk_version + "/vstest.console.dll"
        runner_files.append(tc.sdk)
    host = _runtime_host(ctx)
    use_windows_native = windows_tools(ctx)
    host_inputs = resolve_host_inputs(host, allow_direct = not use_windows_native or unified_native_tools(ctx))
    layout_entries, runtime_files = _split_layout_entries(ctx, runtime, split_inputs)
    launch_request = ctx.actions.declare_file(ctx.label.name + ".launch.json")
    request_data = {
        "runtimeHost": _host_request(ctx, host, direct = host_inputs.direct),
        "entry": "" if split_inputs != None else _runfile(ctx, runtime),
        "assembly": name,
        "testOptions": {
            "protocol": ctx.attr.test_protocol,
            "coverage": ctx.attr.test_coverage,
            "coverageSources": coverage_sources if ctx.attr.test_coverage else {},
            "coverageCollector": _runfile(ctx, ctx.attr.test_coverage_collector[MSBuildTestToolInfo].directory) + "/" + ctx.attr.test_coverage_collector[MSBuildTestToolInfo].path if ctx.attr.test_coverage_collector else None,
            "settings": _runfile(ctx, ctx.file.test_settings) if ctx.file.test_settings else None,
            "settingsOutput": ctx.attr.test_settings_output or None,
            "filterArgument": ctx.attr.test_filter_argument,
            "allowEmpty": ctx.attr.allow_empty_tests,
            "diagnostics": ctx.attr.test_diagnostics,
            "outputDirectories": ctx.attr.test_output_dirs,
            "workingDirectory": ctx.attr.test_working_directory or None,
            "runner": runner,
            "adapters": [_runfile(ctx, tool[MSBuildTestToolInfo].directory) + "/" + tool[MSBuildTestToolInfo].path for tool in ctx.attr.test_adapters],
        },
        "data": [{"source": _runfile(ctx, row.file), "path": row.destination} for row in runtime_data.to_list()],
    }
    if layout_entries != None:
        request_data["runtimeLayout"] = layout_entries
    ctx.actions.write(launch_request, json.encode(request_data))
    data_files = [row.file for row in runtime_data.to_list()] + ([ctx.file.test_settings] if ctx.file.test_settings else [])
    if use_windows_native:
        files = runtime_files + [host_inputs.input] + data_files
        transitive = depset(transitive = [host_inputs.files] + runner_files)
        return windows_launcher(ctx, use_windows_native, launch_request, files, transitive, tool = "artifact_tools", outputs = depset(runtime_files), environment = ctx.attr.env)
    native_tools = target_native_tools(ctx)
    if native_tools and unified_native_tools(ctx):
        launcher = ctx.actions.declare_file(ctx.label.name)
        script = """#!/usr/bin/env bash
set -euo pipefail
export RULES_MSBUILD_RUNFILES="$runfiles_context"
resolve_runfile %s
artifact_tools="$RULES_MSBUILD_RESOLVED_RUNFILE"
resolve_runfile %s
request="$RULES_MSBUILD_NATIVE_RUNFILE"
exec "$artifact_tools" test-protocol "$request" "$@"
""" % (
            _quote(_runfile(ctx, native_tools.artifact_tools)),
            _quote(_runfile(ctx, launch_request)),
        )
        write_shell_script(ctx, launcher, script)
        runfiles = shell_runfiles(
            ctx,
            files = [launcher, native_tools.artifact_tools, launch_request] + runtime_files + [host_inputs.input] + data_files,
            transitive_files = depset(transitive = [host_inputs.files] + runner_files),
        )
        return [RunEnvironmentInfo(environment = ctx.attr.env), DefaultInfo(executable = shell_launcher(ctx, launcher), files = depset(runtime_files), runfiles = runfiles)]
    adapter_host = _adapter_host(ctx, host)
    adapter_inputs = resolve_host_inputs(adapter_host)
    launcher = ctx.actions.declare_file(ctx.label.name)
    script = """#!/usr/bin/env bash
set -euo pipefail
export RULES_MSBUILD_RUNFILES="$runfiles_context"
%s
resolve_runfile %s
runner="$RULES_MSBUILD_NATIVE_RUNFILE"
resolve_runfile %s
request="$RULES_MSBUILD_NATIVE_RUNFILE"
exec "$dotnet" "$runner" test-protocol "$request" "$@"
""" % (
        bash_dotnet_host_prelude(
            ctx,
            adapter_inputs.input,
            adapter_inputs.direct,
            adapter_host.entry_point,
            root_var = "adapter_root",
            native_root_var = "adapter_native_root",
            exe_var = "dotnet",
        ),
        _quote(_runfile(ctx, tc.runner)),
        _quote(_runfile(ctx, launch_request)),
    )
    write_shell_script(ctx, launcher, script)
    host_list = [host_inputs.input] + ([adapter_inputs.input] if adapter_inputs.input != host_inputs.input else [])
    runfiles = shell_runfiles(
        ctx,
        files = [launcher, tc.runner, launch_request] + runtime_files + host_list + data_files,
        transitive_files = depset(transitive = [host_inputs.files, adapter_inputs.files, tc.runner_support] + runner_files),
    )
    return [RunEnvironmentInfo(environment = ctx.attr.env), DefaultInfo(executable = shell_launcher(ctx, launcher), files = depset(runtime_files), runfiles = runfiles)]
