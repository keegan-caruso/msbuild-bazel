#!/usr/bin/env bash
# Standalone fallback for hosts without the Bazel dev SDK. Build the tools in Release first.
set -euo pipefail
source "$(dirname -- "${BASH_SOURCE[0]}")/env.sh"
cd "$REPO_ROOT"
export RULES_MSBUILD_TEST_ROOT="$REPO_ROOT"
bash scripts/dotnet.sh run --project tests/managed/ManagedTests.csproj -c Release -- -parallelMode none "$@"
