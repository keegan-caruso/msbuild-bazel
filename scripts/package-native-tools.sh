#!/usr/bin/env bash
# Package a publish directory on the producer or a release staging host.
set -euo pipefail
source "$(dirname -- "${BASH_SOURCE[0]}")/env.sh"
out=$(cd "${1:?publish directory required}" && pwd)
rid=${2:?runtime identifier required}
pack=${3:?Native AOT runtime pack required}
archive="rules-msbuild-tools-$rid.tar.gz"
suffix=
case "$rid" in
    win-x64|win-arm64) suffix=.exe ;;
    linux-x64|linux-arm64|osx-arm64) ;;
    *) echo "Unsupported native tool platform: $rid" >&2; exit 1 ;;
esac
mkdir "$out/licenses"
cp "$REPO_ROOT/LICENSE" "$REPO_ROOT/THIRD_PARTY_NOTICES.md" "$out/licenses/"
cp "$DOTNET_ROOT/LICENSE.txt" "$out/licenses/dotnet.txt"
cp "$DOTNET_ROOT/ThirdPartyNotices.txt" "$out/licenses/dotnet-notices.txt"
cp "$pack/LICENSE.TXT" "$out/licenses/runtime.txt"
cp "$pack/THIRD-PARTY-NOTICES.TXT" "$out/licenses/runtime-notices.txt"
printf '%s\n' "$rid" > "$out/RID"
COPYFILE_DISABLE=1 tar -czf "$out/$archive" -C "$out" RID licenses -C "$out/bin" \
    "Tooling$suffix" "ArtifactTools$suffix" "BuildLauncher$suffix" SHA256SUMS
(
    cd "$out"
    if command -v sha256sum >/dev/null; then
        sha256sum "$archive" </dev/null
    else
        shasum -a 256 "$archive"
    fi | tee "$archive.sha256"
)
