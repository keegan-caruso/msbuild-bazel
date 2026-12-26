set -euo pipefail

# Bazel buffers action stdout. Publish only VMR milestones for the live
# observer while preserving the complete log for failure diagnostics.
log_build() {
    if ! "$@" 2>&1 | tee build.log |
        { grep --line-buffered -E '\[[0-9:.]+\] Building [[:alnum:]-]+' || test $? -eq 1; } > repositories.log; then
        tail -120 build.log
        echo "SDK source build failed. Last repository event and first errors from build.log:" >&2
        tail -1 repositories.log >&2
        grep -Em 8 '(: |^)error( [[:alnum:]]+)?:|CMake Error|FAILED:' build.log >&2 ||
            grep -R -m2 "error NU" artifacts/log src/source-build-reference-packages/artifacts/log 2>/dev/null | head -40 >&2 || true
        exit 1
    fi
}

disable_vmr_publish() {
    sha256sum -c <<'HASHES'
df2d47c986323efd7bc4b416c96822c1622ce830d8243b1cc33cc9f7f79ec7c2  build.sh
9d7158ac6afb7d69365a57c13c1c46d184567230e86d04ae50a5b15761e0e347  build.proj
HASHES
    sed -i 's|/p:Publish=true|/p:Publish=false|' build.sh
    sed -i '/finish-source-only.proj/d' build.proj
}

select_vmr_entry() {
    local entry="$1"
    sha256sum -c <<'HASHES'
6934d14f378df34fc061b951a16c5fd27fb0ba0e8854ebdab419097747427b5c  repo-projects/dotnet.proj
HASHES
    sed -i "s/Include=\"sdk\" Condition/Include=\"$entry\" Condition/" repo-projects/dotnet.proj
}
if [[ ${BASH_SOURCE[0]} != "$0" ]]; then return; fi

export PATH=/usr/lib/llvm-18/bin:$PATH
export CC=clang-18 CXX=clang++-18
. /etc/os-release
test "$ID/$VERSION_ID" = ubuntu/26.04
test "$(uname -m)" = aarch64
clang-18 -dumpmachine | grep -E "^aarch64-.*linux-gnu$"
clang-18 --version | grep -F "clang version 18.1.8"

export DOTNET_PROCESSOR_COUNT=2 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false NuGetAudit=false
export TAR_OPTIONS=--no-same-owner
./prep-source-build.sh --no-sdk --no-bootstrap --no-artifacts --no-prebuilts > preparation.log 2>&1 || { tail -100 preparation.log; echo "SDK preparation failed. See preparation.log excerpt above." >&2; exit 1; }
if test -f /tmp/sdk-stage.sh; then
    source /tmp/sdk-stage.sh
fi
# The signed VMR's final SDK packaging step has a complete installer layout.
# Hand it directly to the VMR's finish targets before per-repo cleanup runs.
# Pin each edit independently so a source update requires reviewing the handoff.
sha256sum -c <<'HASHES'
52e51d02477d463ae12f77f936b5e1d261dc73922f303ced5113b94e6e4d88b4  src/sdk/src/Layout/redist/targets/GenerateArchives.targets
8ebdc97ffae642890fefdf58bfca420b2e8f165f1abe06e488c8978c7792eb76  eng/extract-sdk-archive.proj
a9df0b1835be8a2a36175fc02f74d56626d6abdaeda617dee170160e6a33435c  eng/PublishSourceBuild.props
9e9c2e4b245248af706306b2151f56ac957bc6bc32c6651d0c7168a248409f09  Directory.Build.targets
HASHES
cat > src/sdk/src/Layout/redist/targets/GenerateArchives.targets <<'TARGETS'
<Project>
  <Target Name="GenerateArchives" DependsOnTargets="GenerateInstallerLayout" AfterTargets="AfterBuild">
    <MakeDir Directories="/source/artifacts/obj" />
    <Exec Command="cp -aT &quot;$(RedistInstallerLayoutPath)&quot; /source/artifacts/obj/extracted-dotnet-sdk" />
  </Target>
</Project>
TARGETS
sed -i '/<Target Name="ExtractSdkArchive"/,/<\/Target>/d' eng/extract-sdk-archive.proj
sed -i '/<Target Name="DetermineSourceBuiltSdkVersion"/,/<\/Target>/c\  <Target Name="DetermineSourceBuiltSdkVersion"><PropertyGroup><SourceBuiltSdkVersion>11.0.100</SourceBuiltSdkVersion></PropertyGroup></Target>' Directory.Build.targets
# Preserve the source-build leak checks on the same SDK files.
sed -i 's|<SdkArchive Include=.*|<SdkArchive Include="$(DotNetSdkExtractDir)**/*" />|' eng/PublishSourceBuild.props
log_build /usr/bin/time -v -o build.time ./build.sh -sb --clean-while-building --configuration Release --arch arm64 --official-build-id 20261029.18 --source-repository https://github.com/dotnet/dotnet --source-version 297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f /p:BuildInParallel=false
test -z "$(find artifacts/assets -name 'dotnet-sdk-*.tar.gz' -print -quit)"
if declare -F finish_component >/dev/null; then
    finish_component
    tar -cf result.tar build.time repositories.log
    exit 0
fi
sdk=artifacts/obj/extracted-dotnet-sdk
test -x "$sdk/dotnet"
test -f "$sdk/sdk/11.0.100/MSBuild.dll"
test -f "$sdk/host/fxr/11.0.0/libhostfxr.so"
for framework in Microsoft.NETCore.App Microsoft.AspNetCore.App; do
    stamp="$sdk/shared/$framework/11.0.0/.version"
    test "$(head -n 1 "$stamp")" = 297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f
    test "$(sed -n '2p' "$stamp")" = 11.0.0
done
"$sdk/dotnet" --info > sdk-info.txt
mv "$sdk" result
# Bazel normalizes output modes and may stage files as symlinks. Record the
# original metadata for the optional distribution archive.
(cd result && LC_ALL=C find . -mindepth 1 -printf '%P\t%m\t%l\n' | LC_ALL=C sort) > sdk.modes
mv sdk.modes result/
mkdir evidence
tail -c 65536 preparation.log > evidence/preparation.log
tail -c 65536 build.log > evidence/build.log
cp build.time sdk-info.txt repositories.log evidence/
tar --sort=name --mtime=@0 --owner=0 --group=0 --numeric-owner -cf result.tar -C evidence preparation.log build.log build.time sdk-info.txt repositories.log
