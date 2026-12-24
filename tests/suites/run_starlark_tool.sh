#!/usr/bin/env bash
set -euo pipefail
tool="$(realpath "$1")"
shift
cd "${BUILD_WORKSPACE_DIRECTORY:?Run with bazel run}"
exec "$tool" "$@"
