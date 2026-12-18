#!/usr/bin/env bash
# Optional host check for the local producer. No SDK inputs are requested.
set -euo pipefail

fail() {
    echo "Source SDK preflight failed. $*" >&2
    exit 1
}

[[ "$(uname -s)/$(uname -m)" == Linux/aarch64 ]] || fail "Use native Ubuntu 26.04 ARM64."
source /etc/os-release
[[ "$ID/$VERSION_ID" == ubuntu/26.04 ]] || fail "Use Ubuntu 26.04 ARM64."
launcher=${RULES_MSBUILD_BAZEL:-${RULES_MSBUILD_BAZELISK:-}}
if [[ -z "$launcher" ]]; then
    launcher=$(command -v bazel || command -v bazelisk) || fail "Set RULES_MSBUILD_BAZEL or install Bazelisk."
fi
for tool in "$launcher" gpg gpgv dpkg-deb tar unshare df; do
    command -v "$tool" >/dev/null || fail "Install $tool before building the SDK."
done
for account in "$(id -u)" "$(id -g)"; do
    [[ "$account" == 0 || "$account" == 1000 ]] || fail "The SDK build root supports only UID and GID 0 or 1000."
done

# Probe the kernel without requiring a host installation of Bubblewrap.
unshare --user --map-root-user --net --pid --fork --mount-proc true ||
    fail "The worker must allow user, network and PID namespaces and nested proc mounts."

base=$("$launcher" "$@" info output_base)
available=$(df -BG --output=avail "$base" | tail -1)
echo "Bazel output base $base has $available available."
if (( ${available%G} < 60 )); then
    echo "A fresh SDK build may need 60 GiB free. Reuse the output base for app edits." >&2
fi
echo "Source SDK host checks passed."
