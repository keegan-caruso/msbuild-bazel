#!/usr/bin/env bash
# Preserve raw MSBuild outputs between calls and keep user state in scratch.
set -euo pipefail
sdk=$(realpath "$1"); workspace=$(realpath "$2"); scratch=$(realpath "$3"); shift 3
mkdir -p "$scratch/.local/share" "$scratch/tmp"
cd "$workspace"
exec env -i DOTNET_ROOT="$sdk" DOTNET_HOST_PATH="$sdk/dotnet" \
    NUGET_PACKAGES="$workspace/.nuget" HOME="$scratch" DOTNET_CLI_HOME="$scratch" \
    PATH=/usr/bin:/bin TMPDIR="$scratch/tmp" LANG=C.UTF-8 TZ=UTC \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 DOTNET_NOLOGO=1 \
    MSBUILDDISABLENODEREUSE=1 "$sdk/dotnet" "$@"
