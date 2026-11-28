#!/usr/bin/env bash
# Run the unmodified csharp-ls tool with an explicit matching SDK.
set -euo pipefail
if [[ $# -lt 2 ]]; then
    echo 'Usage: server.sh SDK_ROOT CSHARP_LS_DLL [csharp-ls arguments...]' >&2
    exit 2
fi
export DOTNET_ROOT="$1"
server="$2"
shift 2
export DOTNET_HOST_PATH="$DOTNET_ROOT/dotnet"
export MSBUILD_EXE_PATH="$DOTNET_ROOT/sdk/11.0.100/MSBuild.dll"
exec "$DOTNET_HOST_PATH" "$server" "$@"
