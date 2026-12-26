#!/usr/bin/env bash
# Source from repository scripts; do not depend on a previous shell's exports.
REPO_ROOT="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
export RULES_MSBUILD_DOTNET_ROOT="${RULES_MSBUILD_DOTNET_ROOT:-$REPO_ROOT/.tools/dotnet}"
export DOTNET_ROOT="$RULES_MSBUILD_DOTNET_ROOT"
export DOTNET_CLI_HOME="$REPO_ROOT/.cache/dotnet-home"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_CLI_USE_MSBUILD_SERVER=false MSBUILDUSESERVER=0
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export DOTNET_NOLOGO=1
export NUGET_PACKAGES="$REPO_ROOT/.cache/nuget/packages"
export PATH="$REPO_ROOT/.tools/bin:$DOTNET_ROOT:$PATH"

# Carry the selected version into generated workspaces without a .bazelversion.
case "$(uname -s)" in
    MINGW*|MSYS_NT*)
        export RULES_MSBUILD_BAZELISK="${RULES_MSBUILD_BAZELISK:-$REPO_ROOT/.tools/bin/bazelisk.exe}"
        export RULES_MSBUILD_BAZEL="${RULES_MSBUILD_BAZEL:-$RULES_MSBUILD_BAZELISK}"
        ;;
    *)
        export RULES_MSBUILD_BAZELISK="${RULES_MSBUILD_BAZELISK:-$REPO_ROOT/.tools/bin/bazelisk}"
        export RULES_MSBUILD_BAZEL="${RULES_MSBUILD_BAZEL:-$REPO_ROOT/scripts/bazel-launcher.sh}"
        ;;
esac
export USE_BAZEL_VERSION="${USE_BAZEL_VERSION:-$(cat "$REPO_ROOT/.bazelversion")}"
export BAZELISK_HOME="${BAZELISK_HOME:-$REPO_ROOT/.cache/bazelisk}"

sha256_file() {
    if command -v shasum >/dev/null; then
        shasum -a 256 "$@"
    elif command -v sha256sum >/dev/null; then
        sha256sum "$@" </dev/null
    else
        echo 'Missing shasum or sha256sum' >&2
        return 1
    fi
}

native_tool_suffix() {
    case "${1:?runtime identifier required}" in
        win-x64|win-arm64) printf '.exe\n' ;;
        linux-x64|linux-arm64|osx-arm64) ;;
        *) echo "Unsupported native tool platform: $1" >&2; return 1 ;;
    esac
}
