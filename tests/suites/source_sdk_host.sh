#!/usr/bin/env bash
set -euo pipefail
sdk_dir="$PWD/msbuild/source_sdk"
assert_contains() { grep -Fq -- "$2" "$1" || { cat "$1" >&2; echo "Missing: $2" >&2; exit 1; }; }
# Check early host rejection without fetching inputs or starting a producer.
(
    uname() { echo unsupported; }
    if (source "$sdk_dir/preflight.sh") > "$TEST_TMPDIR/preflight.log" 2>&1; then
        echo "Unsupported source SDK host accepted" >&2
        exit 1
    fi
    assert_contains "$TEST_TMPDIR/preflight.log" "Use native Ubuntu 26.04 ARM64."
)

# Simulate the supported host and verify that startup options precede info.
(
    uname() { if [[ $1 == -s ]]; then echo Linux; else echo aarch64; fi; }
    source() { ID=ubuntu VERSION_ID=26.04; }
    id() { echo 1000; }
    gpg() { :; }
    gpgv() { :; }
    dpkg-deb() { :; }
    unshare() { :; }
    df() { [[ "$3" == "/work/base" ]] && echo 80G; }
    launcher() {
        [[ "$*" == '--batch --output_base=/work/base info output_base' ]] || return 1
        echo /work/base
    }
    RULES_MSBUILD_BAZEL=launcher
    RULES_MSBUILD_BAZELISK=missing
    . "$sdk_dir/preflight.sh" --batch --output_base=/work/base
    unset RULES_MSBUILD_BAZEL
    RULES_MSBUILD_BAZELISK=launcher
    . "$sdk_dir/preflight.sh" --batch --output_base=/work/base
)

(
    cd "$TEST_TMPDIR"
    # Preserve the first diagnostic even when it falls outside the log tail.
    if (
        source "$sdk_dir/build-native.sh"
        log_build bash -c 'echo "[10:00:00.00] Building roslyn"; echo "App.csproj: error NU1101: missing"; printf "%s\n" {1..150}; exit 7'
    ) > failure.log 2>&1; then
        echo "VMR failure lost in log pipeline" >&2
        exit 1
    fi
    assert_contains failure.log "Building roslyn"
    assert_contains failure.log "App.csproj: error NU1101: missing"
)
