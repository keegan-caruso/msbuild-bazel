#!/usr/bin/env bash
# Preserve the caller's workspace while selecting this repository's Bazel version.
set -euo pipefail
repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
export USE_BAZEL_VERSION="${USE_BAZEL_VERSION:-$(cat "$repo_root/.bazelversion")}"
export BAZELISK_HOME="${BAZELISK_HOME:-$repo_root/.cache/bazelisk}"
case "$(uname -s)" in
    MINGW*|MSYS_NT*) default_bazelisk="$repo_root/.tools/bin/bazelisk.exe" ;;
    *) default_bazelisk="$repo_root/.tools/bin/bazelisk" ;;
esac
if [[ -n "${RULES_MSBUILD_BAZEL:-}" && ! "$RULES_MSBUILD_BAZEL" -ef "${BASH_SOURCE[0]}" ]]; then
    runner="$RULES_MSBUILD_BAZEL"
elif [[ -n "${RULES_MSBUILD_BAZELISK:-}" ]]; then
    runner="$RULES_MSBUILD_BAZELISK"
elif [[ -x "$default_bazelisk" ]]; then
    runner="$default_bazelisk"
elif command -v bazelisk >/dev/null 2>&1; then
    runner="$(command -v bazelisk)"
else
    echo 'Install bazelisk or run bash scripts/setup.sh first.' >&2
    exit 1
fi
if [[ ! -x "$runner" ]]; then
    echo "Missing Bazel launcher: $runner (run bash scripts/setup.sh first)." >&2
    exit 1
fi
# Bazel handles --version before parsing startup options.
if [[ "${1:-}" == --version ]]; then exec "$runner" "$@"; fi
case "${RULES_MSBUILD_BAZEL_MODE:-server}" in
    server) exec "$runner" "$@" ;;
    batch) RULES_MSBUILD_BAZEL_MODE=server exec "$runner" --batch "$@" ;;
    *) echo 'RULES_MSBUILD_BAZEL_MODE must be batch or server.' >&2; exit 2 ;;
esac
