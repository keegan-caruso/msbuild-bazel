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

fail() {
    echo "SDK doctor failed. $*" >&2
    exit 1
}

if [[ $selection != downloaded && $(uname -s) != Linux ]]; then
    fail "Use the Debian 13 x64 or ARM64 source-build image."
fi
case "$(uname -s)" in
    Linux) os=linux ;;
    Darwin) os=osx ;;
    MINGW*|MSYS*) os=win ;;
    *) fail "Unsupported operating system: $(uname -s)" ;;
esac
case "$(uname -m)" in
    aarch64|arm64) arch=arm64 ;;
    x86_64|amd64) arch=x64 ;;
    *) fail "Unsupported architecture: $(uname -m)" ;;
esac
echo "Host $os-$arch"
echo "SDK $sdk ($selection)"
echo "Runtime $runtime"
echo "Declared platforms $platforms"
[[ " $platforms " == *" $os-$arch "* ]] || fail "Add $os-$arch to dotnet.sdk platforms for a local build."
if [[ $selection != downloaded ]]; then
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
        toolchain_sha256=$(<"$(dirname -- "${BASH_SOURCE[0]}")/../debian-trixie.sha256")
    fi
    manifest=/etc/rules-msbuild-toolchain.json
    actual=$(sha256sum "$manifest") || fail "Missing toolchain manifest at $manifest."
    [[ "${actual%% *}" == "$toolchain_sha256" ]] || fail "Toolchain manifest does not match the declared Debian lock."
    echo "Debian 13 source-build toolchain manifest verified."
fi
if [[ -n ${BUILD_WORKSPACE_DIRECTORY:-} ]]; then cd "$BUILD_WORKSPACE_DIRECTORY"; fi
storage=false
if [[ ${1:-} == --storage ]]; then
    storage=true
    shift
fi
launcher=${RULES_MSBUILD_BAZEL:-${RULES_MSBUILD_BAZELISK:-bazel}}
command -v "$launcher" >/dev/null || fail "Set RULES_MSBUILD_BAZEL to your Bazel launcher."
if [[ $doctor == true ]]; then
    # Do not print rc lines or endpoints. They may contain credentials.
    rc=$(mktemp)
    trap 'rm -f "$rc"' EXIT
    base=$("$launcher" "$@" info --announce_rc output_base 2>"$rc") || fail "Run bazel info output_base to diagnose the workspace."
    for cache in disk_cache remote_cache; do
        if grep -Eq -- "--$cache=[^[:space:]]+" "$rc"; then
            echo "$cache option found in Bazel rc settings (connectivity unchecked)."
        else
            echo "$cache option not observed in Bazel rc settings."
        fi
    done
else
    base=$("$launcher" "$@" info output_base)
fi
if [[ $os == linux ]]; then
    available=$(df -BG --output=avail "$base" | tail -1)
    if [[ $selection != downloaded ]] && (( ${available%G} < 60 )); then
        echo "A fresh source build may need 60 GiB free. Reuse the output base for app edits." >&2
    fi
else
    available=$(df -Pk "$base" | awk 'END {printf "%.1f GiB", $4 / 1048576}')
fi
echo "Bazel output base $base has $available available."
if [[ $storage == true ]]; then
    [[ -d "$base" && "$base" == /* && "$base" != / ]] || fail "Invalid Bazel output base."
    echo "Disk usage in KiB (allocated blocks, links are not followed)"
    for name in external execroot sandbox; do
        if [[ -d "$base/$name" ]]; then
            du -sk "$base/$name" || fail "Stop active builds and check permissions before measuring storage."
        fi
    done
    echo "The output base excludes separately configured disk and repository caches."
fi
echo "SDK host checks passed."
