#!/usr/bin/env bash
# Standalone preflight defaults to the reference build. The module extension
# embeds the same checks in @SDK//:doctor with the resolved selection.
set -euo pipefail
doctor=false
selection="source"
platforms="linux-arm64"
sdk="11.0.100"
runtime="11.0.0"
# BAZEL_SDK_SELECTION

fail() {
    echo "SDK doctor failed. $*" >&2
    exit 1
}

if [[ $selection != downloaded && "$(uname -s)/$(uname -m)" != Linux/aarch64 ]]; then
    fail "Use native Ubuntu 26.04 ARM64."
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
if [[ $selection != downloaded ]]; then
    source /etc/os-release
    [[ "$ID/$VERSION_ID" == ubuntu/26.04 ]] || fail "Use Ubuntu 26.04 ARM64."
    for tool in dpkg-deb tar unshare df; do
        command -v "$tool" >/dev/null || fail "Install $tool before building the SDK."
    done
    if [[ $selection != downloaded-standalone ]]; then
        for tool in gpg gpgv; do
            command -v "$tool" >/dev/null || fail "Install $tool before building the SDK."
        done
    fi
    for account in "$(id -u)" "$(id -g)"; do
        [[ "$account" == 0 || "$account" == 1000 ]] || fail "The SDK build root supports only UID and GID 0 or 1000."
    done
    unshare --user --map-root-user --net --pid --fork --mount-proc true ||
        fail "The worker must allow user, network and PID namespaces and nested proc mounts."
    echo "Native tools and namespace probe passed."
fi
[[ " $platforms " == *" $os-$arch "* ]] || fail "Add $os-$arch to dotnet.sdk platforms for a local build."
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
