#!/usr/bin/env bash
set -euo pipefail
# Source SDK qualification supplies a fresh fixture.
if [[ ${SCENARIO:-} == visual_basic && -n ${SOURCE_SDK_VB_ROOT:-} ]]; then
    export BIT_WORKSPACE_DIR="$SOURCE_SDK_VB_ROOT/fixture"
fi
if [[ ${OS:-} == Windows_NT ]]; then
    if [[ -n ${BIT_WORKSPACE_DIR:-} ]]; then
        export BIT_WORKSPACE_DIR="$(cygpath -am "$BIT_WORKSPACE_DIR")"
        export BIT_BAZEL_BINARY="$(cygpath -am "$BIT_BAZEL_BINARY")"
    fi
    export TEST_TMPDIR="$(cygpath -am "$TEST_TMPDIR")"
fi
if [[ -n ${BIT_WORKSPACE_DIR:-} ]]; then
    set --
else
    export HOME="$TEST_TMPDIR" DOTNET_CLI_HOME="$TEST_TMPDIR" NUGET_PACKAGES="$TEST_TMPDIR/packages"
    export DOTNET_CLI_USE_MSBUILD_SERVER=false MSBUILDUSESERVER=0 MSBUILDDISABLENODEREUSE=1
fi
exec "$INTEGRATION_HOST" "$INTEGRATION_TOOL/Integration.dll" "$@"
