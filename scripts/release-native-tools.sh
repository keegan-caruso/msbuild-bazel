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
rid=$(bash scripts/dotnet.sh msbuild tools/Tooling/Tooling.csproj -nologo -getProperty:NETCoreSdkRuntimeIdentifier)
rid=${rid%$'\r'}
archive="rules-msbuild-tools-$rid.tar.gz"
bash scripts/publish-native-tools.sh "$out/bin"
version=$(bash scripts/dotnet.sh msbuild tools/Tooling/Tooling.csproj -nologo -getProperty:BundledNETCoreAppPackageVersion)
bash scripts/package-native-tools.sh "$out" "$rid" "$NUGET_PACKAGES/microsoft.netcore.app.runtime.nativeaot.$rid/${version%$'\r'}"
if [[ $# == 2 ]]; then
    gh release upload "$2" "$out/$archive" "$out/$archive.sha256"
fi
