#!/usr/bin/env bash
# Standalone managed tests. Build the tools in Release first.
set -euo pipefail
repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"
RULES_MSBUILD_DOTNET_ROOT="${RULES_MSBUILD_DOTNET_ROOT:-$(bash scripts/bazel.sh run //tests/suites:dotnet -- --print-sdk-root)}"
export RULES_MSBUILD_DOTNET_ROOT
export DOTNET_ROOT="$RULES_MSBUILD_DOTNET_ROOT"
export DOTNET_CLI_HOME="$repo_root/.cache/dotnet-home"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export DOTNET_CLI_USE_MSBUILD_SERVER=false MSBUILDUSESERVER=0
export NUGET_PACKAGES="$repo_root/.cache/nuget/packages"
export RULES_MSBUILD_TEST_ROOT="$repo_root"
if [[ ! -x "$DOTNET_ROOT/dotnet" ]]; then
    echo "Missing dotnet under $DOTNET_ROOT" >&2
    exit 1
fi
exec "$DOTNET_ROOT/dotnet" run --project tests/managed/ManagedTests.csproj -c Release -- -parallelMode none "$@"
