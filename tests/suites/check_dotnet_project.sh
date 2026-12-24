#!/usr/bin/env bash
set -euo pipefail
dotnet="$(realpath "$1")"
project="$2"
scratch="$(mktemp -d "${TEST_TMPDIR:-/tmp}/dotnet-check-XXXXXXXX")"
trap 'rm -rf "$scratch"' EXIT
export DOTNET_ROOT="${dotnet%/*}"
export DOTNET_CLI_HOME="$scratch/home" HOME="$scratch/home" TMPDIR="$scratch/tmp"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export DOTNET_CLI_USE_MSBUILD_SERVER=false MSBUILDUSESERVER=0 MSBUILDDISABLENODEREUSE=1
export DOTNET_MULTILEVEL_LOOKUP=0 NUGET_PACKAGES="$scratch/packages"
mkdir -p "$scratch/home" "$scratch/tmp" "$scratch/empty" "$scratch/work"
printf '%s\n' '<configuration><packageSources><clear/></packageSources><fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>' > "$scratch/NuGet.Config"
cp -RL tools .editorconfig "$scratch/work/"
chmod -R u+w "$scratch/work"
cd "$scratch/work"
"$dotnet" build "$project" --configuration Release --no-incremental -warnaserror \
    -p:IsAotCompatible=false \
    -p:UseSharedCompilation=false \
    -p:RestoreSources="$scratch/empty" \
    -p:RestoreConfigFile="$scratch/NuGet.Config" \
    -p:NuGetAudit=false
"$dotnet" format "$project" --verify-no-changes --no-restore --severity warn
