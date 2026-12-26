#!/usr/bin/env bash
# Compare actual expanded Bazel parameter files with independent Starlark oracles.
set -euo pipefail
diff -u "$2" "$1"
diff -u "$4" "$3"
