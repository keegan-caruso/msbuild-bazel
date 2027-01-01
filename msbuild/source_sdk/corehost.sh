#!/bin/bash
# Replay the .NET 11 VMR host invocation using its pinned version inputs.
set -euo pipefail
# shellcheck disable=SC1091
source ./versions.sh --version-only
# shellcheck disable=SC2154
target=debian.13-$arch
sha256sum -c <<'HASHES'
823994365eb4f3000f4fdcd823e56ea9124fc2e48a8de583ee7fc7672a4d1fd4  src/native/corehost/hostmisc/trace.c
HASHES
# shellcheck disable=SC2154
if [[ -f $root/trace.c ]]; then
    cp "$root/trace.c" src/native/corehost/hostmisc/trace.c
fi

# shellcheck disable=SC2154
./src/native/corehost/build.sh Release "$arch" -commithash "$revision" -os linux \
    -cmakeargs "-DVERSION_FILE_PATH=$PWD/artifacts/obj/_version.c" \
    -portablebuild=false -keepnativesymbols -ninja -runtimeflavor CoreCLR \
    /p:OfficialBuildId=20261119.104 -targetrid "$target" -numproc 2 \
    -cmakeargs -DCLR_CMAKE_BUILD_HOST_TESTS=FALSE -cmakeargs -DCLR_CMAKE_BUILD_HOST_PRODUCT=TRUE
mkdir "$root/result"
cp "artifacts/bin/$target.Release/corehost/"{dotnet,libhostfxr.so,libhostpolicy.so} "$root/result/"
tar --sort=name --mtime=@0 --owner=0 --group=0 --numeric-owner -cf "$root/result.tar" -C "$root/result" .
