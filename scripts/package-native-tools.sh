#!/usr/bin/env bash
# Package a publish directory on the producer or a release staging host.
set -euo pipefail
source "$(dirname -- "${BASH_SOURCE[0]}")/env.sh"
out=$(cd "${1:?publish directory required}" && pwd)
rid=${2:?runtime identifier required}
pack=${3:?Native AOT runtime pack required}
archive="rules-msbuild-tools-$rid.tar.gz"
suffix=$(native_tool_suffix "$rid")
mkdir "$out/licenses"
cp "$REPO_ROOT/LICENSE" "$REPO_ROOT/THIRD_PARTY_NOTICES.md" "$out/licenses/"
cp "$DOTNET_ROOT/LICENSE.txt" "$out/licenses/dotnet.txt"
cp "$DOTNET_ROOT/ThirdPartyNotices.txt" "$out/licenses/dotnet-notices.txt"
cp "$pack/LICENSE.TXT" "$out/licenses/runtime.txt"
cp "$pack/THIRD-PARTY-NOTICES.TXT" "$out/licenses/runtime-notices.txt"
printf '%s\n' "$rid" > "$out/RID"
COPYFILE_DISABLE=1 tar -czf "$out/$archive" -C "$out" RID licenses -C "$out/bin" \
    "Tooling$suffix" "ArtifactTools$suffix" SHA256SUMS
(
    cd "$out"
    sha256_file "$archive" | tee "$archive.sha256"
)
