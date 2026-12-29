#!/usr/bin/env bash
set -euo pipefail
export DOTNET_CLI_HOME="$TEST_TMPDIR" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
dotnet="$(realpath "$1")"
sdk="${RULES_MSBUILD_DOTNET_ROOT:-${DOTNET_ROOT:-}}"
if [[ -n "$sdk" ]]; then
    dotnet="$sdk/${dotnet##*/}"
fi
actual="$("$dotnet" --version)"
if [[ "${actual%$'\r'}" != "$2" ]]; then
    echo "SDK version differs: expected $2, got $actual" >&2
    exit 1
fi

# Use the invoking Bazel version without downloading or launching another Bazel.
actual="bazel $3"
bazel="${RULES_MSBUILD_BAZEL:-${RULES_MSBUILD_BAZELISK:-}}"
if [[ -n "$bazel" ]]; then
    actual="$("$bazel" --version)"
    actual="${actual%$'\r'}"
fi
expected="bazel ${USE_BAZEL_VERSION:-$4}"
if [[ "$actual" != "$expected" && "$actual" != "$expected- (@non-git)" ]]; then
    echo "Bazel version differs: expected $expected, got $actual" >&2
    exit 1
fi
echo "Toolchain checks passed"
