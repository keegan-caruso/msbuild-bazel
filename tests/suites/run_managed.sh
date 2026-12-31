#!/usr/bin/env bash
# Resolve the SDK, assembly and tools before changing out of the runfiles root.
set -euo pipefail
dotnet="$(realpath "$1")"
assembly="$PWD/$2"
case_name="$3"
shift 3
while [[ $# -gt 0 && $1 != -- ]]; do
    export "${1%%=*}=$PWD/${1#*=}"
    shift
done
export RULES_MSBUILD_DOTNET_ROOT="${dotnet%/*}" DOTNET_ROOT="${dotnet%/*}"
export HOME="$TEST_TMPDIR" DOTNET_CLI_HOME="$TEST_TMPDIR" NUGET_PACKAGES="$TEST_TMPDIR/packages"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export DOTNET_CLI_USE_MSBUILD_SERVER=false MSBUILDUSESERVER=0
export TMPDIR="$TEST_TMPDIR" TMP="$TEST_TMPDIR" TEMP="$TEST_TMPDIR"

if [[ $case_name == self-test ]]; then
    shift # -- separates tool bindings from workspace-relative fixture files.
    export RULES_MSBUILD_TEST_ROOT="$TEST_TMPDIR/fixture"
    mkdir "$RULES_MSBUILD_TEST_ROOT"
    for file in "$@"; do
        case "/$file/" in
            //*|*/../*|/?:/*|*\\*) echo "Expected a workspace-relative input: $file" >&2; exit 1 ;;
        esac
        [[ -f $file ]] || { echo "Expected a fixture file: $file" >&2; exit 1; }
    done
    # Copy all declared files in one batch, following Bazel runfile symlinks.
    if [[ $OSTYPE == darwin* ]]; then
        COPYFILE_DISABLE=1 tar -chf - -- "$@" | tar -xf - -C "$RULES_MSBUILD_TEST_ROOT"
    else
        cp -L --parents -- "$@" "$RULES_MSBUILD_TEST_ROOT"
    fi
    chmod -R u+w "$RULES_MSBUILD_TEST_ROOT"
    cd "$RULES_MSBUILD_TEST_ROOT"
    exec "$dotnet" "$assembly" self-test
fi

# xUnit changes directories before running cases.
export RULES_MSBUILD_TEST_ROOT="$PWD"
"$dotnet" "$assembly" -class "$case_name" -noColor -result-junit "$XML_OUTPUT_FILE"
# An out-of-date class filter must never silently pass.
grep -q '<testcase ' "$XML_OUTPUT_FILE"
