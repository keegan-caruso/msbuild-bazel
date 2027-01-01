set -euo pipefail

# The producer repository binds this to the architecture of the pinned SDK.
sdk_arch=@SDK_ARCH@

check_worker_arch() {
    local machine
    case "$sdk_arch" in
        arm64) machine=aarch64 ;;
        x64) machine=x86_64 ;;
        *) echo "Invalid SDK architecture: $sdk_arch" >&2; return 1 ;;
    esac
    if [[ $(uname -m) != "$machine" ]] || ! clang-22 -dumpmachine | grep -E "^$machine(-[^-]+)?-linux-gnu$"; then
        echo "Expected a Linux $machine worker and matching Clang target for linux-$sdk_arch." >&2
        return 1
    fi
}

# Bazel buffers action stdout. Publish only VMR milestones for the live
# observer while preserving the complete log for failure diagnostics.
log_build() {
    if ! "$@" 2>&1 | tee build.log |
        { grep --line-buffered -E '\[[0-9:.]+\] Building [[:alnum:]-]+' || test $? -eq 1; } |
        tee repositories.log > "${RULES_MSBUILD_SDK_PROGRESS:-/dev/null}"; then
        tail -120 build.log
        echo "SDK source build failed. Last repository event and first errors from build.log:" >&2
        tail -1 repositories.log >&2
        grep -Em 8 '(: |^)error( [[:alnum:]]+)?[[:blank:]]*:|CMake Error|FAILED:' build.log >&2 ||
            grep -R -m2 "error NU" artifacts/log src/source-build-reference-packages/artifacts/log 2>/dev/null | head -40 >&2 || true
        exit 1
    fi
}

build_vmr() {
    # NuGet must set ZIP timestamps before restore records package hashes.
    # Pass the properties to the VMR and to child MSBuild processes launched
    # by individual repos. Never repack signed inputs or component handoffs.
    export Deterministic=true DeterministicTimestamp=1980-01-01T00:00:00Z
    local TIMEFORMAT='VMR elapsed %3R s, user %3U s, system %3S s'
    time log_build ./build.sh -sb --clean-while-building \
        --configuration Release --arch "$sdk_arch" --official-build-id 20261119.4 \
        --source-repository https://github.com/dotnet/dotnet \
        --source-version @VMR_REVISION@ /p:BuildInParallel=false \
        /p:Deterministic="$Deterministic" /p:DeterministicTimestamp="$DeterministicTimestamp"
    cat repositories.log >&2
}

write_report() {
    # Leave clocks and live progress in scratch. Completion order can vary.
    LC_ALL=C sed -nE 's/^.*\[[0-9:.]+\] Building ([[:alnum:]_.-]+)\.\.\.done.*/\1/p' repositories.log |
        LC_ALL=C sort -u > repositories.txt
    tar --sort=name --mtime=@0 --owner=0 --group=0 --numeric-owner --mode=0644 -cf result.tar repositories.txt
}

# Arcade creates the runtime tarballs before the VMR records their SHA-512
# hashes. Normalize tar entries and the pigz header at that point.
pin_runtime_archive_times() {
    sed -i -e 's/--numeric-owner/--sort=name --mtime=@315532800 --numeric-owner/' \
        -e 's/| pigz /| pigz -n /' "$1"
}

# CleanupRepo backs up project.assets.json before deleting repo artifacts.
# Wait for Unix deletion before WritePackageUsageData enumerates the tree.
sync_repo_cleanup() {
    local targets=repo-projects/Directory.Build.targets
    sed 's|>nohup \(rm -rf "$(RepoArtifactsDir)"\) .* &amp;</RepoCleanCommand>|>\1</RepoCleanCommand>|' "$targets" > "$targets.tmp"
    mv "$targets.tmp" "$targets"
}

disable_vmr_publish() {
    sha256sum -c <<'HASHES'
df2d47c986323efd7bc4b416c96822c1622ce830d8243b1cc33cc9f7f79ec7c2  build.sh
9d7158ac6afb7d69365a57c13c1c46d184567230e86d04ae50a5b15761e0e347  build.proj
HASHES
    sed -i 's|/p:Publish=true|/p:Publish=false|' build.sh
    sed -i '/finish-source-only.proj/d' build.proj
}

# The signed VMR has no .git. Use each package's own repository and the
# SourceRevisionId forwarded by externalPackages/projects/Directory.Build.targets.
# PackTag also controls which projects pack, so leave it alone.
pin_otel_links() {
    local repo=$1 revision=$2 props=$1/build/Common.prod.props
    {
        sed -n '1,/<Target Name="IncludeReadmeAndReleaseNotesInPackages"/p' "$props"
        cat <<TARGET
    <Error Condition="'\$(RepositoryUrl)' != 'https://github.com/open-telemetry/$repo' Or '\$(SourceRevisionId)' != '$revision'"
           Text="Unexpected $repo source metadata." />
    <PropertyGroup>
      <GitHubPermalinkUrl>\$(RepositoryUrl)/blob/\$(SourceRevisionId)</GitHubPermalinkUrl>
TARGET
        sed -n '/<MarkdownCommentRegex>/p' "$props"
        echo '    </PropertyGroup>'
        sed '1,/GitInformationDebug/d' "$props"
    } > "$props.tmp"
    mv "$props.tmp" "$props"
}

pin_otel_sources() (
    cd src/source-build-assets/src/externalPackages/src || return 1
    sha256sum -c <<'HASHES' || return 1
171a28ec02bfd6b766f2923db1e8b4f4759dbb96bc8bf85ffd74f051b2796f3c  opentelemetry-dotnet/build/Common.prod.props
6c4771c099b80a06affd4ab3cb28deb889153aa562b90debb743427896418fbf  opentelemetry-dotnet-contrib/build/Common.prod.props
HASHES
    pin_otel_links opentelemetry-dotnet 9db92a4e978b4ae432183c790259be48a475578f
    pin_otel_links opentelemetry-dotnet-contrib 0f4a2340b6ea7e5cad83efe2d6d73574794d6388
)

# Proto restores only netstandard2.0. If Release evaluates those same NuGet
# imports it can silently omit the other frameworks' XLIFF targets.
isolate_fsharp_restore() {
    local props=src/fsharp/src/FSharp.Core/Directory.Build.props
    sha256sum -c <<'HASHES'
2d338eb76d04e8d75cfcaa17931dd8ad9f926fb2230769aba008cd141d50b706  src/fsharp/src/FSharp.Core/Directory.Build.props
HASHES
    sed '$d' "$props" > "$props.tmp"
    cat >> "$props.tmp" <<'PROPS'
  <PropertyGroup Condition="'$(Configuration)' == 'Proto'">
    <MSBuildProjectExtensionsPath>$(BaseIntermediateOutputPath)Proto/</MSBuildProjectExtensionsPath>
  </PropertyGroup>
</Project>
PROPS
    mv "$props.tmp" "$props"
}

select_vmr_entry() {
    local entry="$1"
    sha256sum -c <<'HASHES'
6934d14f378df34fc061b951a16c5fd27fb0ba0e8854ebdab419097747427b5c  repo-projects/dotnet.proj
HASHES
    sed -i "s/Include=\"sdk\" Condition/Include=\"$entry\" Condition/" repo-projects/dotnet.proj
}
if [[ ${BASH_SOURCE[0]} != "$0" ]]; then return; fi

export PATH=/usr/lib/llvm-22/bin:$PATH
export CC=clang-22 CXX=clang++-22
. /etc/os-release
test "$ID/$VERSION_ID" = debian/13
check_worker_arch
clang-22 --version | grep -F "clang version 22.1.8"

# Both the runtime's build-commons.sh and direct CMake builds inherit these
# flags. Debian Clang otherwise records the prefix maps themselves. DWARF 5
# also hashes temporary preprocessed assembly containing the sandbox path.
export CFLAGS="-gno-record-command-line -ffile-prefix-map=$PWD=/_/vmr -fdebug-prefix-map=$PWD=/_/vmr"
export CXXFLAGS="$CFLAGS" ASMFLAGS="-gdwarf-4 $CFLAGS"

export DOTNET_PROCESSOR_COUNT=2 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false NuGetAudit=false
export TAR_OPTIONS=--no-same-owner
./prep-source-build.sh --no-sdk --no-bootstrap --no-artifacts --no-prebuilts > preparation.log 2>&1 || { tail -100 preparation.log; echo "SDK preparation failed. See preparation.log excerpt above." >&2; exit 1; }
# Verify the original targets before a stage can edit RepoBuild.
sha256sum -c <<'HASHES'
a6a2c1a048b268be71d8f0610ed03ca57674d62924013840815b2229eccacfac  repo-projects/Directory.Build.targets
HASHES
if [[ -n ${RULES_MSBUILD_SDK_STAGE:-} ]]; then
    # shellcheck source=/dev/null
    source "$RULES_MSBUILD_SDK_STAGE"
else
    pin_otel_sources
fi
case "${RULES_MSBUILD_SDK_COMPONENT:-full}" in
    full|combined|fsharp) isolate_fsharp_restore ;;
esac
# Only final assembly and the independent full build run finish-source-only.
if ! declare -F finish_component >/dev/null; then
    sync_repo_cleanup
fi
# The signed VMR's final SDK packaging step has a complete installer layout.
# Hand it directly to the VMR's finish targets before per-repo cleanup runs.
# Pin each edit independently so a source update requires reviewing the handoff.
sha256sum -c <<'HASHES'
1c119b964abeb3998f8eae29942f3c3dc2c0aa197546b4a04300548ff421c0a5  src/arcade/src/Microsoft.DotNet.Build.Tasks.Archives/build/archives.targets
52e51d02477d463ae12f77f936b5e1d261dc73922f303ced5113b94e6e4d88b4  src/sdk/src/Layout/redist/targets/GenerateArchives.targets
8ebdc97ffae642890fefdf58bfca420b2e8f165f1abe06e488c8978c7792eb76  eng/extract-sdk-archive.proj
a9df0b1835be8a2a36175fc02f74d56626d6abdaeda617dee170160e6a33435c  eng/PublishSourceBuild.props
9e9c2e4b245248af706306b2151f56ac957bc6bc32c6651d0c7168a248409f09  Directory.Build.targets
HASHES
pin_runtime_archive_times src/arcade/src/Microsoft.DotNet.Build.Tasks.Archives/build/archives.targets
cat > src/sdk/src/Layout/redist/targets/GenerateArchives.targets <<'TARGETS'
<Project>
  <Target Name="GenerateArchives" DependsOnTargets="GenerateInstallerLayout" AfterTargets="AfterBuild">
    <Error Condition="'$(SourceBuiltArtifactsBasePath)' == ''" Text="Missing VMR source root." />
    <MakeDir Directories="$(SourceBuiltArtifactsBasePath)/artifacts/obj" />
    <Exec Command="cp -aT &quot;$(RedistInstallerLayoutPath)&quot; &quot;$(SourceBuiltArtifactsBasePath)/artifacts/obj/extracted-dotnet-sdk&quot;" />
  </Target>
</Project>
TARGETS
sed -i '/<Target Name="ExtractSdkArchive"/,/<\/Target>/d' eng/extract-sdk-archive.proj
sed -i '/<Target Name="DetermineSourceBuiltSdkVersion"/,/<\/Target>/c\  <Target Name="DetermineSourceBuiltSdkVersion"><PropertyGroup><SourceBuiltSdkVersion>@SDK_VERSION@</SourceBuiltSdkVersion></PropertyGroup></Target>' Directory.Build.targets
# Preserve the source-build leak checks on the same SDK files.
sed -i 's|<SdkArchive Include=.*|<SdkArchive Include="$(DotNetSdkExtractDir)**/*" />|' eng/PublishSourceBuild.props
build_vmr
test -z "$(find artifacts/assets -name 'dotnet-sdk-*.tar.gz' -print -quit)"
if declare -F finish_component >/dev/null; then
    finish_component
    write_report
    exit 0
fi
sdk=artifacts/obj/extracted-dotnet-sdk
test -x "$sdk/dotnet"
test -f "$sdk/sdk/@SDK_VERSION@/MSBuild.dll"
test -f "$sdk/host/fxr/@RUNTIME_VERSION@/libhostfxr.so"
for framework in Microsoft.NETCore.App Microsoft.AspNetCore.App; do
    stamp="$sdk/shared/$framework/@RUNTIME_VERSION@/.version"
    test "$(head -n 1 "$stamp")" = @VMR_REVISION@
    test "$(sed -n '2p' "$stamp")" = @RUNTIME_VERSION@
done
"$sdk/dotnet" --info >&2
mv "$sdk" result
# Bazel normalizes output modes and may stage files as symlinks. Record the
# original metadata for the optional distribution archive.
(cd result && LC_ALL=C find . -mindepth 1 -printf '%P\t%m\t%l\t%y\n' | LC_ALL=C sort) > sdk.modes
mv sdk.modes result/
write_report
