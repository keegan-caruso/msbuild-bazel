#!/usr/bin/env bash
set -euo pipefail
source "$(dirname -- "${BASH_SOURCE[0]}")/env.sh"
cd "$REPO_ROOT"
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
for prerequisite in curl "$archive_tar"; do
    command -v "$prerequisite" >/dev/null || { echo "Missing prerequisite: $prerequisite" >&2; exit 1; }
done
if ! command -v shasum >/dev/null && ! command -v sha256sum >/dev/null; then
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
    local archive="$REPO_ROOT/.cache/downloads/$hash" stamp="$REPO_ROOT/.tools/$name.sha256"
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
        temporary="$(mktemp -d "$REPO_ROOT/.tools/dotnet.XXXXXX")"
        "$archive_tar" --no-same-owner -xf "$archive" -C "$temporary"
        rm -rf "$REPO_ROOT/.tools/dotnet"
        mv "$temporary" "$REPO_ROOT/.tools/dotnet"
    else
        temporary="$(mktemp "$executable.partial.XXXXXX")"
        cp "$archive" "$temporary"
        chmod 755 "$temporary"
        mv -f "$temporary" "$executable"
    fi
    temporary=
    printf '%s\n' "$hash" > "$stamp"
}
install_tool dotnet "$dotnet_version" "$dotnet_url" "$dotnet_sha256" "$REPO_ROOT/.tools/dotnet/dotnet$exe_suffix"
install_tool bazelisk "$bazelisk_version" "$bazelisk_url" "$bazelisk_sha256" "$REPO_ROOT/.tools/bin/bazelisk$exe_suffix"
case "${1:-}" in
    ''|--toolchain-only) ;;
    *) echo 'Usage: setup.sh [--toolchain-only]' >&2; exit 2 ;;
esac
for script in scripts/*.sh; do bash -n "$script"; done
bash scripts/tooling.sh setup-starlark --check ${1:+"$1"}
