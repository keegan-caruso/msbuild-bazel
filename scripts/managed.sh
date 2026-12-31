#!/usr/bin/env bash
# Build from the checkout with its pinned SDK, then run in the caller's workspace.
project="${1:?expected repository-relative project path}"
shift
caller="$PWD"
set -euo pipefail
repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"
if [[ -z "${RULES_MSBUILD_DOTNET_ROOT:-}" ]]; then
    bazel=("${RULES_MSBUILD_BAZEL:-${RULES_MSBUILD_BAZELISK:-bazelisk}}")
    # Relay startup precedes guest DNS mapping. A read-only recovery probe
    # must also avoid the guest's default cache during SDK acquisition.
    if [[ "$project" == tests/graph_build/Cache/Cache.csproj ]]; then
        bazel+=(--ignore_all_rc_files)
    fi
    case "${RULES_MSBUILD_BAZEL_MODE:-server}" in
        batch) bazel+=(--batch) ;;
        server) ;;
        *) echo 'RULES_MSBUILD_BAZEL_MODE must be batch or server.' >&2; exit 2 ;;
    esac
    RULES_MSBUILD_DOTNET_ROOT="$("${bazel[@]}" run //tests/suites:dotnet -- --print-sdk-root | tr -d '\r' | awk 'NF { line = $0 } END { print line }')"
fi
export RULES_MSBUILD_DOTNET_ROOT
export DOTNET_ROOT="$RULES_MSBUILD_DOTNET_ROOT"
export DOTNET_CLI_HOME="$repo_root/.cache/dotnet-home"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export DOTNET_CLI_USE_MSBUILD_SERVER=false MSBUILDUSESERVER=0
export NUGET_PACKAGES="$repo_root/.cache/nuget/packages"
export RULES_MSBUILD_TEST_ROOT="$repo_root"
dotnet="$DOTNET_ROOT/dotnet"
case "$(uname -s)" in
    MINGW*|MSYS_NT*|CYGWIN*)
        if [[ -x "$DOTNET_ROOT/dotnet.exe" ]]; then
            dotnet="$DOTNET_ROOT/dotnet.exe"
        fi
        ;;
esac
if [[ ! -x "$dotnet" ]]; then
    echo "Missing dotnet under $DOTNET_ROOT" >&2
    exit 1
fi
if [[ "$project" == tests/managed/ManagedTests.csproj ]]; then
    exec "$dotnet" run --project "$project" -c Release -- "$@"
fi
output="$repo_root/.cache/managed/${project%/*}"
"$dotnet" build "$project" --artifacts-path "$output" -c Release -o "$output/app" \
    --nologo -v:q -p:UseSharedCompilation=false -p:NuGetAudit=false >&2
assembly="${project##*/}"
cd "$caller"
exec "$dotnet" "$output/app/${assembly%.csproj}.dll" "$@"
