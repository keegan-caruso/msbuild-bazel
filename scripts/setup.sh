#!/usr/bin/env bash
set -euo pipefail
repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"
with_dotnet=0
case "$#:${1:-}" in
    0:) ;;
    1:--with-dotnet) with_dotnet=1 ;;
    *) echo 'Usage: setup.sh [--with-dotnet]' >&2; exit 2 ;;
esac
archive_tar="${RULES_MSBUILD_TAR:-tar}"
exe_suffix=
case "$(uname -s):$(uname -m)" in
    Linux:x86_64|Linux:aarch64|Linux:arm64|Darwin:arm64) ;;
    MINGW*:x86_64|MSYS_NT*:x86_64|MINGW*:aarch64|MINGW*:arm64|MSYS_NT*:aarch64|MSYS_NT*:arm64)
        archive_tar="${RULES_MSBUILD_TAR:-$(cygpath -u "$WINDIR")/System32/tar.exe}"
        exe_suffix=.exe
        ;;
    *) echo 'The bootstrap supports Linux x86-64/ARM64, macOS ARM64 and Windows x64/ARM64 with Git Bash.' >&2; exit 1 ;;
esac
prerequisites=(curl)
if [[ "$with_dotnet" == 1 ]]; then
    prerequisites+=("$archive_tar")
fi
for prerequisite in "${prerequisites[@]}"; do
    command -v "$prerequisite" >/dev/null || { echo "Missing prerequisite: $prerequisite" >&2; exit 1; }
done
if command -v shasum >/dev/null; then
    sha256_file() { shasum -a 256 "$@"; }
elif command -v sha256sum >/dev/null; then
    sha256_file() { sha256sum "$@" </dev/null; }
else
    echo 'Missing shasum or sha256sum' >&2
    exit 1
fi
source scripts/toolchain-pins.sh
mkdir -p .cache/downloads .tools/bin
temporary=
cleanup() {
    if [[ -n "$temporary" ]]; then rm -rf -- "$temporary"; fi
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
install_tool() {
    local name="$1" version="$2" url="$3" hash="$4" executable="$5"
    local archive="$repo_root/.cache/downloads/$hash" stamp="$repo_root/.tools/$name.sha256"
    if [[ -x "$executable" && -f "$stamp" && "$(cat "$stamp")" == "$hash" ]]; then
        printf '%s %s: already installed\n' "$name" "$version"
        return
    fi
    if [[ ! -f "$archive" ]]; then
        temporary="$(mktemp "$archive.partial.XXXXXX")"
        curl --fail --location --silent --show-error --retry 3 --connect-timeout 20 --max-time 300 "$url" --output "$temporary"
        mv "$temporary" "$archive"
        temporary=
    fi
    local digest checksum_output
    checksum_output="$(sha256_file "$archive")"
    read -r digest _ <<< "$checksum_output"
    if [[ "$digest" != "$hash" ]]; then
        rm -f "$archive"
        echo "Checksum mismatch for $name; removed download." >&2
        exit 1
    fi
    if [[ "$name" == dotnet ]]; then
        temporary="$(mktemp -d "$repo_root/.tools/dotnet.XXXXXX")"
        "$archive_tar" --no-same-owner -xf "$archive" -C "$temporary"
        rm -rf "$repo_root/.tools/dotnet"
        mv "$temporary" "$repo_root/.tools/dotnet"
    else
        temporary="$(mktemp "$executable.partial.XXXXXX")"
        cp "$archive" "$temporary"
        chmod 755 "$temporary"
        mv -f "$temporary" "$executable"
    fi
    temporary=
    printf '%s\n' "$hash" > "$stamp"
}
if [[ "$with_dotnet" == 1 ]]; then
    install_tool dotnet "$dotnet_version" "$dotnet_url" "$dotnet_sha256" "$repo_root/.tools/dotnet/dotnet$exe_suffix"
fi
install_tool bazelisk "$bazelisk_version" "$bazelisk_url" "$bazelisk_sha256" "$repo_root/.tools/bin/bazelisk$exe_suffix"
for script in scripts/*.sh; do bash -n "$script"; done
