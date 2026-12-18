set -euo pipefail
export PATH=/usr/lib/llvm-18/bin:$PATH
export CC=clang-18 CXX=clang++-18
. /etc/os-release
test "$ID/$VERSION_ID" = ubuntu/26.04
test "$(uname -m)" = aarch64
clang-18 -dumpmachine | grep -E "^aarch64-.*linux-gnu$"
clang-18 --version | grep -F "clang version 18.1.8"

export DOTNET_PROCESSOR_COUNT=2 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false NuGetAudit=false
export TAR_OPTIONS=--no-same-owner
./prep-source-build.sh --no-sdk --no-bootstrap --no-artifacts --no-prebuilts > preparation.log 2>&1 || { tail -100 preparation.log; exit 1; }
/usr/bin/time -v -o build.time ./build.sh -sb --clean-while-building --configuration Release --arch arm64 --official-build-id 20261029.18 --source-repository https://github.com/dotnet/dotnet --source-version 297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f /p:BuildInParallel=false > build.log 2>&1 || { tail -120 build.log; grep -R -m2 "error NU" artifacts/log src/source-build-reference-packages/artifacts/log 2>/dev/null | head -40 || true; exit 1; }
mapfile -t archives < <(find artifacts/assets/Release/Sdk -name 'dotnet-sdk-*.tar.gz')
test "${#archives[@]}" = 1
mkdir result
cp "${archives[0]}" result/sdk.tar.gz
artifacts/obj/extracted-dotnet-sdk/dotnet --info > sdk-info.txt
mkdir evidence
tail -c 65536 preparation.log > evidence/preparation.log
tail -c 65536 build.log > evidence/build.log
cp build.time sdk-info.txt evidence/
tar --sort=name --mtime=@0 --owner=0 --group=0 --numeric-owner -cf result.tar -C evidence preparation.log build.log build.time sdk-info.txt
