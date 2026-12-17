#!/usr/bin/env bash
# Publish the three host tools with the repository SDK and the host's native linker.
set -euo pipefail
if [[ $# != 1 || -z "$1" || -e "$1" || -L "$1" ]]; then
    echo 'Usage: bash scripts/publish-native-tools.sh NEW_DIRECTORY' >&2
    exit 2
fi
output=$1
source "$(dirname -- "${BASH_SOURCE[0]}")/env.sh"
dotnet="$REPO_ROOT/scripts/dotnet.sh"
# Use the SDK's architecture, including when Git Bash runs under emulation.
rid=$(bash "$dotnet" msbuild tools/Tooling/Tooling.csproj -nologo -getProperty:NETCoreSdkRuntimeIdentifier)
rid=${rid%$'\r'}
case "$rid" in
    win-x64|win-arm64) suffix=.exe ;;
    linux-x64|linux-arm64|osx-arm64) suffix= ;;
    *) echo "Unsupported native tool platform: $rid" >&2; exit 1 ;;
esac
if command -v sha256sum >/dev/null; then
    checksum=(sha256sum)
else
    checksum=(shasum -a 256)
fi

mkdir -p "$REPO_ROOT/.cache"
scratch=$(mktemp -d "$REPO_ROOT/.cache/native-publish.XXXXXXXX")
trap 'rm -rf -- "$scratch"' EXIT
mkdir "$scratch/bin"
for tool in Tooling ArtifactTools BuildLauncher; do
    bash "$dotnet" publish "tools/$tool/$tool.csproj" -c Release -r "$rid" \
        --artifacts-path "$scratch/build" -o "$scratch/$tool" \
        -p:PublishAot=true -p:DebugType=None -p:UseSharedCompilation=false
    cp "$scratch/$tool/$tool$suffix" "$scratch/bin/"
done
(
    cd "$scratch/bin"
    "${checksum[@]}" "Tooling$suffix" "ArtifactTools$suffix" "BuildLauncher$suffix" </dev/null > SHA256SUMS
)
mkdir -p -- "$(dirname -- "$output")"
mkdir -- "$output"
mv "$scratch/bin/"* "$output/"
