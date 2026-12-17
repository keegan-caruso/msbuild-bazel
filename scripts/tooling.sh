#!/usr/bin/env bash
set -euo pipefail
source "$(dirname -- "${BASH_SOURCE[0]}")/env.sh"
if [[ -n "${RULES_MSBUILD_NATIVE_TOOLING:-}" ]]; then
    exec "$RULES_MSBUILD_NATIVE_TOOLING" "$REPO_ROOT" "$@"
fi
bash "$REPO_ROOT/scripts/dotnet.sh" build "$REPO_ROOT/tools/Tooling/Tooling.csproj" --configuration Release --nologo >&2
exec "$DOTNET_ROOT/dotnet" "$REPO_ROOT/tools/Tooling/bin/Release/net11.0/Tooling.dll" "$REPO_ROOT" "$@"
