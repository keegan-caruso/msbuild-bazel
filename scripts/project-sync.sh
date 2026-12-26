#!/usr/bin/env bash
# Evaluate locally during synchronization; ordinary Bazel builds do not call this.
set -euo pipefail
source "$(dirname -- "${BASH_SOURCE[0]}")/env.sh"
if [[ $# -lt 2 ]]; then
    echo 'Usage: project-sync.sh /absolute/workspace project.csproj... [--check]' >&2
    exit 2
fi
cd "$REPO_ROOT"
version="$("$DOTNET_ROOT/dotnet" --version)"
version="${version%$'\r'}"
sdk="$DOTNET_ROOT/sdk/$version"
major="${version%%.*}"
bash "$REPO_ROOT/scripts/dotnet.sh" build "$REPO_ROOT/tools/ProjectSync/ProjectSync.csproj" --configuration Release --nologo >&2
payload="$REPO_ROOT/tools/ProjectSync/bin/Release/net${major}.0/ProjectSync.dll"
if [[ ! -f "$payload" ]]; then
    payload="$(bash "$REPO_ROOT/scripts/dotnet.sh" msbuild "$REPO_ROOT/tools/ProjectSync/ProjectSync.csproj" -property:Configuration=Release --nologo -getProperty:TargetPath)"
    payload="${payload%$'\r'}"
fi
exec "$DOTNET_ROOT/dotnet" "$payload" "$1" "$sdk" "${@:2}"
