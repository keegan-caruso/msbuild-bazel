#!/usr/bin/env bash
# Publish the two host tools with the repository SDK and the host's native linker.
set -euo pipefail
if [[ $# -lt 1 || $# -gt 2 || -z "$1" || -e "$1" || -L "$1" ]]; then
    echo 'Usage: bash scripts/publish-native-tools.sh NEW_DIRECTORY [RID]' >&2
    exit 2
fi
output=$1
source "$(dirname -- "${BASH_SOURCE[0]}")/env.sh"
dotnet="$REPO_ROOT/scripts/dotnet.sh"
if [[ $# == 2 && -n "$2" ]]; then
    rid=$2
else
    # Use the SDK's architecture, including when Git Bash runs under emulation.
    rid=$(bash "$dotnet" msbuild tools/Tooling/Tooling.csproj -nologo -getProperty:NETCoreSdkRuntimeIdentifier)
fi
rid=${rid%$'\r'}
suffix=$(native_tool_suffix "$rid")

mkdir -p "$REPO_ROOT/.cache"
scratch=$(mktemp -d "$REPO_ROOT/.cache/native-publish.XXXXXXXX")
trap 'rm -rf -- "$scratch"' EXIT
mkdir "$scratch/bin"
for tool in Tooling ArtifactTools; do
    bash "$dotnet" publish "tools/$tool/$tool.csproj" -c Release -r "$rid" \
        --artifacts-path "$scratch/build" -o "$scratch/$tool" \
        -p:PublishAot=true -p:DebugType=None -p:UseSharedCompilation=false
    cp "$scratch/$tool/$tool$suffix" "$scratch/bin/"
done
(
    cd "$scratch/bin"
    sha256_file "Tooling$suffix" "ArtifactTools$suffix" > SHA256SUMS
)
mkdir -p -- "$(dirname -- "$output")"
mkdir -- "$output"
mv "$scratch/bin/"* "$output/"
