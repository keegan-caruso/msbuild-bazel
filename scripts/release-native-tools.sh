#!/usr/bin/env bash
# Copy the Bazel-built host archive bundle. Upload only to an explicitly named existing release.
set -euo pipefail
if [[ $# -lt 1 || $# -gt 2 || -z "$1" || -e "$1" || -L "$1" ]]; then
    echo 'Usage: bash scripts/release-native-tools.sh NEW_DIRECTORY [RELEASE_TAG]' >&2
    exit 2
fi
repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
mkdir -p -- "$(dirname -- "$1")"
mkdir -- "$1"
out=$(cd "$1" && pwd)
cd "$repo_root"
bazel=("${RULES_MSBUILD_BAZEL:-${RULES_MSBUILD_BAZELISK:-bazelisk}}")
case "${RULES_MSBUILD_BAZEL_MODE:-server}" in
    batch) bazel+=(--batch) ;;
    server) ;;
    *) echo 'RULES_MSBUILD_BAZEL_MODE must be batch or server.' >&2; exit 2 ;;
esac
"${bazel[@]}" build //tests/suites:native_tools
bundle="$("${bazel[@]}" cquery //tests/suites:native_tools --output=files)"
bundle="${bundle%$'\r'}"
cp -RL "$bundle"/. "$out/"
chmod -R u+w "$out"
rid=$(cat "$out/RID")
rid="${rid%$'\r'}"
archive="rules-msbuild-tools-$rid.tar.gz"
if [[ $# == 2 ]]; then
    gh release upload "$2" "$out/$archive" "$out/$archive.sha256"
fi
