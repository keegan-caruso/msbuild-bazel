#!/usr/bin/env bash
@@RUNFILES@@
set -euo pipefail
fail() { echo "msbuild launcher: $*" >&2; exit 1; }
@@HOST@@
@@RESOLVE@@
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
@@COLLECT@@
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
is_test=@@IS_TEST@@
readonly=@@READONLY@@
if [[ "$is_test" = 1 ]]; then
  [[ -z "${TESTBRIDGE_TEST_ONLY:-}" ]] || fail 'Executable test filtering/settings is not supported'
  case "${TEST_TOTAL_SHARDS:-0}" in 0|1) ;; *) fail 'test sharding is not supported' ;; esac
  case "${TEST_SHARD_INDEX:-0}" in 0) ;; *) fail 'test sharding is not supported' ;; esac
fi
[[ -x "$host" ]] || fail 'declared runtime host is missing or not executable'
[[ -f "$input/"@@ASSEMBLY@@ ]] || fail 'declared entry assembly is missing'
scratch="${TEST_TMPDIR:-${TMPDIR:-/tmp}}"
case "$rules_msbuild_platform" in windows) scratch="$(cygpath -au "$scratch")" ;; esac
[[ "$scratch" = /* ]] || scratch="$PWD/$scratch"
if [[ -n "${TEST_TMPDIR:-}" ]]; then export TEST_TMPDIR="$(native_path "$scratch")"; fi
if [[ "$readonly" = 1 ]]; then
  runtime="$input"
else
  temporary=$(mktemp -d "$scratch/msbuild-run-XXXXXXXX")
  runtime="$temporary/"@@WORKING_DIRECTORY@@
  mkdir -p -- "$runtime"
  cp -pRL "$input/." "$runtime/"
  chmod -R u+w "$runtime"
fi
@@SETUP@@
native_runtime="$runtime"
case "$rules_msbuild_platform" in windows) native_runtime="$(native_path "$runtime")" ;; esac
unset CORE_ROOT
@@CORE_ROOT@@
export DOTNET_ROOT="$native_host_root" DOTNET_HOST_PATH="$native_host" DOTNET_MULTILEVEL_LOOKUP=0
export DOTNET_ROOT_X64="$DOTNET_ROOT" DOTNET_ROOT_X86="$DOTNET_ROOT"
export DOTNET_ROOT_ARM="$DOTNET_ROOT" DOTNET_ROOT_ARM64="$DOTNET_ROOT"
if [[ "$is_test" = 1 && "$readonly" != 1 ]]; then
  output="${TEST_UNDECLARED_OUTPUTS_DIR:-$temporary/test-results}"
  case "$rules_msbuild_platform" in windows) output="$(cygpath -au "$output")" ;; esac
  [[ "$output" = /* ]] || output="$PWD/$output"
  mkdir -p -- "$output"
@@OUTPUTS@@
fi
launch=(env -- @@HOST_ENV@@ "$host" "$native_runtime/"@@ASSEMBLY@@ "$@")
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
  if [[ "$status" = @@EXPECTED@@ ]]; then exit 0; fi
  echo "Expected exit code @@EXPECTED@@, received $status" >&2
  [[ "$status" != 0 ]] || status=1
fi
exit "$status"
