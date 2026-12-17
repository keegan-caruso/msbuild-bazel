#!/usr/bin/env bash
# Bazel starts in the main runfiles root. xUnit changes directories before running cases.
set -euo pipefail
export RULES_MSBUILD_TEST_ROOT="$PWD"
dotnet="$(realpath "$1")"
export RULES_MSBUILD_DOTNET_ROOT="${dotnet%/*}" DOTNET_ROOT="${dotnet%/*}"
assembly="$PWD/$2/ManagedTests.dll"
class="$3"
shift 3
for tool in "$@"; do
    export "${tool%%=*}=$PWD/${tool#*=}"
done
export HOME="$TEST_TMPDIR" DOTNET_CLI_HOME="$TEST_TMPDIR" NUGET_PACKAGES="$TEST_TMPDIR/packages"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export DOTNET_CLI_USE_MSBUILD_SERVER=false MSBUILDUSESERVER=0
export TMPDIR="$TEST_TMPDIR" TMP="$TEST_TMPDIR" TEMP="$TEST_TMPDIR"
"$dotnet" "$assembly" -class "$class" -parallelMode none -noColor -result-junit "$XML_OUTPUT_FILE"
# An out-of-date class filter must never silently pass.
grep -q '<testcase ' "$XML_OUTPUT_FILE"
