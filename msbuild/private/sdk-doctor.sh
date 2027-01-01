#!/usr/bin/env bash
# Shared by generated SDK doctors and the standalone source preflight.
set -euo pipefail

fail() {
    echo "SDK doctor failed. $*" >&2
    exit 1
}

sdk_host() {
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
}

sdk_storage() {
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
}
