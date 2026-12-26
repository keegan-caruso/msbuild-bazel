#!/usr/bin/env bash
set -euo pipefail
source "$(dirname -- "${BASH_SOURCE[0]}")/env.sh"
if [[ -n "${RULES_MSBUILD_NATIVE_TOOLING:-}" ]]; then
    exec "$RULES_MSBUILD_NATIVE_TOOLING" "$REPO_ROOT" "$@"
fi
project="$REPO_ROOT/tools/Tooling/Tooling.csproj"
tooling_dll="$(bash "$REPO_ROOT/scripts/dotnet.sh" msbuild "$project" -p:Configuration=Release -getProperty:TargetPath)"
tooling_dll="${tooling_dll%$'\r'}"
if [[ "${RULES_MSBUILD_TOOLING_NO_BUILD:-0}" != 1 || ! -f "$tooling_dll" ]]; then
    bash "$REPO_ROOT/scripts/dotnet.sh" build "$project" --configuration Release --nologo >&2
fi
exec "$DOTNET_ROOT/dotnet" "$tooling_dll" "$REPO_ROOT" "$@"
