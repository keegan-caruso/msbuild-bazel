#!/usr/bin/env bash
# Run outside Git so Source Link metadata cannot change between comparisons.
set -euo pipefail
if [[ $# != 1 || -z "$1" || -e "$1" || -L "$1" ]]; then
    echo 'Usage: bash scripts/check-native-tools.sh NEW_DIRECTORY_OUTSIDE_GIT' >&2
    exit 2
fi
repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
mkdir -p -- "$(dirname -- "$1")"
mkdir -- "$1"
root=$(cd "$1" && pwd -P)
if git -C "$root" rev-parse --is-inside-work-tree >/dev/null 2>&1; then
    echo 'Use a fresh directory outside Git' >&2
    exit 2
fi
cd "$repo_root"
bazel=("${RULES_MSBUILD_BAZEL:-${RULES_MSBUILD_BAZELISK:-bazelisk}}")
if [[ ${RULES_MSBUILD_BAZEL_MODE:-server} == batch ]]; then
    bazel+=(--batch)
fi
"${bazel[@]}" test //tests/suites:toolchain_checks
bash scripts/release-native-tools.sh "$root/release"
rid=$(cat "$root/release/RID")
archive="$root/release/rules-msbuild-tools-$rid.tar.gz"
mkdir "$root/extracted"
tar -xzf "$archive" -C "$root/extracted"
cmp "$root/release/RID" "$root/extracted/RID"
for file in "$root/release/bin/"*; do
    cmp "$file" "$root/extracted/${file##*/}"
done
for notice in LICENSE THIRD_PARTY_NOTICES.md dotnet.txt dotnet-notices.txt runtime.txt runtime-notices.txt; do
    test -s "$root/extracted/licenses/$notice"
done
tools="$root/release/bin"
bash scripts/managed.sh tests/graph_build/Applications/Applications.csproj native-aot "$root/probe" "$tools" "$rid" \
    --archive "$archive"
