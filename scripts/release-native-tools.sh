#!/usr/bin/env bash
# Build a host archive. Upload only to an explicitly named existing release.
set -euo pipefail
if [[ $# -lt 1 || $# -gt 2 || -z "$1" || -e "$1" || -L "$1" ]]; then
    echo 'Usage: bash scripts/release-native-tools.sh NEW_DIRECTORY [RELEASE_TAG]' >&2
    exit 2
fi
source "$(dirname -- "${BASH_SOURCE[0]}")/env.sh"
mkdir -p -- "$(dirname -- "$1")"
mkdir -- "$1"
out=$(cd "$1" && pwd)
cd "$REPO_ROOT"
props=$(bash scripts/dotnet.sh msbuild tools/Tooling/Tooling.csproj -nologo -getProperty:NETCoreSdkRuntimeIdentifier,BundledNETCoreAppPackageVersion)
rid=
version=
while IFS= read -r line; do
    line=${line%$'\r'}
    if [[ $line =~ \"NETCoreSdkRuntimeIdentifier\"[[:space:]]*:[[:space:]]*\"([^\"]+)\" ]]; then
        rid=${BASH_REMATCH[1]}
    elif [[ $line =~ \"BundledNETCoreAppPackageVersion\"[[:space:]]*:[[:space:]]*\"([^\"]+)\" ]]; then
        version=${BASH_REMATCH[1]}
    fi
done <<< "$props"
if [[ -z $rid || -z $version ]]; then
    echo 'Failed to resolve SDK runtime identifier and bundled runtime version.' >&2
    exit 1
fi
archive="rules-msbuild-tools-$rid.tar.gz"
bash scripts/publish-native-tools.sh "$out/bin" "$rid"
bash scripts/package-native-tools.sh "$out" "$rid" "$NUGET_PACKAGES/microsoft.netcore.app.runtime.nativeaot.$rid/$version"
if [[ $# == 2 ]]; then
    gh release upload "$2" "$out/$archive" "$out/$archive.sha256"
fi
