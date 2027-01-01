#!/usr/bin/env bash
# Standalone preflight defaults to the reference build. The module extension
# embeds the same checks in @SDK//:doctor with the resolved selection.
set -euo pipefail
doctor=false
selection="source"
platforms="linux-arm64 linux-x64"
sdk="11.0.101"
runtime="11.0.1"
toolchain_sha256=""
# BAZEL_SDK_SELECTION

if [[ $doctor == false ]]; then
    . "$(dirname -- "${BASH_SOURCE[0]}")/../private/sdk-doctor.sh"
fi
if [[ $(uname -s) != Linux ]]; then
    fail "Use the Debian 13 x64 or ARM64 source-build image."
fi
sdk_host
source /etc/os-release
[[ "$ID/$VERSION_ID" == debian/13 ]] || fail "Use the Debian 13 x64 or ARM64 source-build image."
required=(tar df sha256sum clang-22 lld-22 llvm-strings-22 python3)
if [[ $selection != downloaded-standalone ]]; then
    required+=(gpg gpgv curl git)
fi
for tool in "${required[@]}"; do
    command -v "$tool" >/dev/null || fail "Missing $tool in the source-build image."
done
if [[ -z "$toolchain_sha256" ]]; then
    # Direct script runs use the same pin embedded in generated doctor commands.
    toolchain_sha256=$(<"$(dirname -- "${BASH_SOURCE[0]}")/../source_native/debian-trixie.sha256")
fi
manifest=/etc/rules-msbuild-toolchain.json
actual=$(sha256sum "$manifest") || fail "Missing toolchain manifest at $manifest."
[[ "${actual%% *}" == "$toolchain_sha256" ]] || fail "Toolchain manifest does not match the declared Debian lock."
echo "Debian 13 source-build toolchain manifest verified."
sdk_storage "$@"
if (( ${available%G} < 60 )); then
    echo "A fresh source build may need 60 GiB free. Reuse the output base for app edits." >&2
fi
