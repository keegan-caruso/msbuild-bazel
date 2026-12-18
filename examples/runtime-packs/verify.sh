#!/usr/bin/env bash
set -euo pipefail

# Run ordinary files outside the Bazel runfiles symlink tree.
root=$(mktemp -d "$TEST_TMPDIR/verify.XXXXXX")
cp -RL "$1" "$root/framework"
cp -RL "$2" "$root/self"
cp -RL "$3" "$root/runtime"
pack="$4/11.0.0/runtimes/linux-arm64"

test ! -f "$root/framework/System.Private.CoreLib.dll"
for asset in "$pack"/lib/net11.0/*.dll "$pack"/native/*; do
    cmp "$asset" "$root/self/${asset##*/}"
done
env -i DOTNET_ROOT="$root/runtime" "$root/framework/App" "$root/runtime/shared/Microsoft.NETCore.App/11.0.0"
env -i "$root/self/App" "$root/self"
