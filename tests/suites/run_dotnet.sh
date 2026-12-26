#!/usr/bin/env bash
set -euo pipefail
dotnet="$(realpath "$1")"
shift
export DOTNET_ROOT="${dotnet%/*}"
if [[ $# == 1 && "${1:-}" == --print-sdk-root ]]; then
    case "$(uname -s)" in
        MINGW*|MSYS_NT*) cygpath -m "$DOTNET_ROOT" ;;
        *) printf '%s\n' "$DOTNET_ROOT" ;;
    esac
    exit 0
fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export DOTNET_CLI_USE_MSBUILD_SERVER=false MSBUILDUSESERVER=0
cd "${BUILD_WORKSPACE_DIRECTORY:?Run with bazel run}"
export DOTNET_CLI_HOME="$PWD/.cache/dotnet-home" NUGET_PACKAGES="$PWD/.cache/nuget/packages"
exec "$dotnet" "$@"
