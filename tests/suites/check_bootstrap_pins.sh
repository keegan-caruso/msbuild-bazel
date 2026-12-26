#!/usr/bin/env bash
# ToolChecks verifies the full manifest. Exercise the real shell selector for each host.
set -euo pipefail

uname() {
    case "$1" in
        -s) echo "$system" ;;
        -m) echo "$machine" ;;
        *) return 1 ;;
    esac
}

check_platform() {
    local system="$1" machine="$2"
    source scripts/toolchain-pins.sh
    [[ "$dotnet_url" == *"-$3" && "$bazelisk_url" == *"/bazelisk-$4" ]]
    [[ -n "$dotnet_sha256" && -n "$bazelisk_sha256" ]]
}

check_platform Linux x86_64 linux-x64.tar.gz linux-amd64
x64_sdk="$dotnet_sha256"
x64_launcher="$bazelisk_sha256"
for machine in aarch64 arm64; do
    check_platform Linux "$machine" linux-arm64.tar.gz linux-arm64
    [[ "$dotnet_sha256" != "$x64_sdk" && "$bazelisk_sha256" != "$x64_launcher" ]]
done
check_platform Darwin arm64 osx-arm64.tar.gz darwin-arm64
for shell in MINGW64_NT MSYS_NT; do
    check_platform "$shell-10.0" x86_64 win-x64.zip windows-amd64.exe
    for machine in arm64 aarch64; do
        check_platform "$shell-10.0" "$machine" win-arm64.zip windows-arm64.exe
    done
    # An emulated x64 Git Bash reports the native architecture only in uname -s.
    check_platform "$shell-10.0-26300-ARM64" x86_64 win-arm64.zip windows-arm64.exe
done
for host in Linux:riscv64 UnknownOS:arm64; do
    system="${host%:*}"
    machine="${host#*:}"
    if source scripts/toolchain-pins.sh 2>"$TEST_TMPDIR/error"; then
        echo "Unexpected fallback for $host" >&2
        exit 1
    fi
    grep -q 'Unsupported bootstrap platform' "$TEST_TMPDIR/error"
done
