#!/usr/bin/env bash
# Run outside Git so Source Link metadata cannot change between comparisons.
set -euo pipefail
if [[ $# != 1 || -z "$1" || -e "$1" || -L "$1" ]]; then
    echo 'Usage: bash scripts/check-native-tools.sh NEW_DIRECTORY_OUTSIDE_GIT' >&2
    exit 2
fi
source "$(dirname -- "${BASH_SOURCE[0]}")/env.sh"
mkdir -p -- "$(dirname -- "$1")"
mkdir -- "$1"
root=$(cd "$1" && pwd -P)
if git -C "$root" rev-parse --is-inside-work-tree >/dev/null 2>&1; then
    echo 'Use a fresh directory outside Git' >&2
    exit 2
fi
cd "$REPO_ROOT"
rid=$(bash scripts/dotnet.sh msbuild tools/Tooling/Tooling.csproj -nologo -getProperty:NETCoreSdkRuntimeIdentifier)
rid=${rid%$'\r'}
bash scripts/publish-native-tools.sh "$root/native"
tool="$root/native/Tooling"
if [[ $rid == win-* ]]; then tool="$tool.exe"; fi
RULES_MSBUILD_NATIVE_TOOLING="$tool" bash scripts/check.sh
"${RULES_MSBUILD_PYTHON:-python3}" tests/graph_build/native_aot.py "$root/probe" "$root/native" "$rid"
