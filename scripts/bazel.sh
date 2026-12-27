#!/usr/bin/env bash
# Preserve the caller's workspace while selecting this repository's Bazel version.
set -euo pipefail
repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
export USE_BAZEL_VERSION="${USE_BAZEL_VERSION:-$(cat "$repo_root/.bazelversion")}"
if [[ -n "${RULES_MSBUILD_BAZEL:-}" && ! "$RULES_MSBUILD_BAZEL" -ef "${BASH_SOURCE[0]}" ]]; then
    runner="$RULES_MSBUILD_BAZEL"
elif [[ -n "${RULES_MSBUILD_BAZELISK:-}" ]]; then
    runner="$RULES_MSBUILD_BAZELISK"
elif command -v bazelisk >/dev/null 2>&1; then
    runner="$(command -v bazelisk)"
else
    echo 'Install Bazelisk on PATH or set RULES_MSBUILD_BAZELISK to its executable.' >&2
    exit 1
fi
if [[ ! -x "$runner" ]]; then
    echo "Missing Bazel launcher: $runner" >&2
    exit 1
fi
# Bazel handles --version before parsing startup options.
if [[ "${1:-}" == --version ]]; then exec "$runner" "$@"; fi
case "${RULES_MSBUILD_BAZEL_MODE:-server}" in
    server) exec "$runner" "$@" ;;
    batch) RULES_MSBUILD_BAZEL_MODE=server exec "$runner" --batch "$@" ;;
    *) echo 'RULES_MSBUILD_BAZEL_MODE must be batch or server.' >&2; exit 2 ;;
esac
