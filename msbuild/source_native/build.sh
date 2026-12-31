#!/bin/bash
# Run on the pinned Debian worker. All paths arrive as separate action arguments.
set -euo pipefail
umask 022

absolute() {
    case "$1" in
        /*) printf '%s\n' "$1" ;;
        *) printf '%s/%s\n' "$PWD" "$1" ;;
    esac
}

pin=$1
manifest=$2
archive=$3
report=$(absolute "$4")
mode=$5
entry=$(absolute "$6")
shift 6
if command -v sha256sum >/dev/null; then
    digest=$(sha256sum < "$manifest")
else
    # macOS qualification fixture.
    digest=$(shasum -a 256 < "$manifest")
fi
if [[ ${digest%% *} != "$(< "$pin")" ]]; then
    echo "Toolchain manifest does not match the declared Debian lock: $manifest" >&2
    exit 1
fi

case "$mode" in
    runtime) scratch=${report%/*}/native-scratch ;;
    sdk)
        # F# Source Link and LLD version definitions embed absolute paths.
        # linux-sandbox supplies a private disk-backed temp mount per action.
        scratch=${TMPDIR:-/tmp}/rules-msbuild-vmr
        ;;
    *) exit 2 ;;
esac
# Only clean up a directory we successfully claimed.
mkdir -m 700 "$scratch"
cleanup() {
    rm -rf "$scratch"
    if [[ $mode == sdk ]]; then rm -f "${report%/*}/repositories.log"; fi
}
trap cleanup EXIT

source_dir=$scratch/source
mkdir "$source_dir"
tar -xkf "$archive" -C "$source_dir"
environment=(PATH=/usr/bin:/bin LANG=C.UTF-8 TZ=UTC SOURCE_DATE_EPOCH=315532800
             ZERO_AR_DATE=1 EXTRA_LDFLAGS=-Wl,--build-id=sha1)
if [[ $mode == sdk ]]; then
    while [[ $1 == --source-part ]]; do
        tar -xkf "$2" -C "$source_dir"
        shift 2
    done
    tar -xkf "$entry" -C "$source_dir"
    script=$source_dir/build-native.sh
    # Keep the VMR caches outside the signed source tree.
    temp=$scratch/.tmp
    environment+=("RULES_MSBUILD_SDK_PROGRESS=${report%/*}/repositories.log")
    if [[ $1 == --stage ]]; then
        inputs=$scratch/sdk-inputs
        mkdir "$inputs"
        environment+=("RULES_MSBUILD_SDK_STAGE=$(absolute "$2")" "RULES_MSBUILD_SDK_INPUTS=$inputs")
        shift 2
        while [[ $1 == --input ]]; do
            ln -s "$(absolute "$2")" "$inputs/${2##*/}"
            shift 2
        done
    fi
else
    script=$entry
    temp=$source_dir/.tmp
fi
mkdir "$temp"
(cd "$source_dir" && env -i "${environment[@]}" HOME="$temp" TMPDIR="$temp" /bin/bash "$script")

cp "$source_dir/result.tar" "$report"
for destination in "$@"; do
    item=$source_dir/result/${destination##*/}
    if [[ $mode == sdk && -d $item && ! -L $item ]]; then
        # Bazel may pre-create empty tree outputs on another filesystem.
        if [[ -d $destination ]]; then rmdir "$destination"; fi
        mv "$item" "$destination"
    else
        cp "$item" "$destination"
    fi
done
