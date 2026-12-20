#!/usr/bin/env bash
set -euo pipefail
if [[ ${OS:-} == Windows_NT ]]; then
    export BIT_WORKSPACE_DIR="$(cygpath -am "$BIT_WORKSPACE_DIR")"
    export BIT_BAZEL_BINARY="$(cygpath -am "$BIT_BAZEL_BINARY")"
    export TEST_TMPDIR="$(cygpath -am "$TEST_TMPDIR")"
fi
exec "$INTEGRATION_HOST" "$INTEGRATION_TOOL/Integration.dll"
