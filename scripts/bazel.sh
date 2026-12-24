#!/usr/bin/env bash
set -euo pipefail
source "$(dirname -- "${BASH_SOURCE[0]}")/env.sh"
cd "$REPO_ROOT"
if [[ ! -x "$RULES_MSBUILD_BAZEL" ]]; then
    echo 'Run bash scripts/setup.sh first.' >&2
    exit 1
fi
# Bazel handles --version before parsing startup options.
if [[ "${1:-}" == --version ]]; then exec "$RULES_MSBUILD_BAZEL" "$@"; fi
case "${RULES_MSBUILD_BAZEL_MODE:-server}" in
    server) exec "$RULES_MSBUILD_BAZEL" "$@" ;;
    batch) exec "$RULES_MSBUILD_BAZEL" --batch "$@" ;;
    *) echo 'RULES_MSBUILD_BAZEL_MODE must be batch or server.' >&2; exit 2 ;;
esac
