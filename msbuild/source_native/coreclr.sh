#!/bin/bash
# Recreate the runtime.proj native Release configuration of the signed .NET 11 VMR.
set -euo pipefail
umask 022
test "$(sha256sum < /etc/rules-msbuild-toolchain.json | cut -d' ' -f1)" = "$(cat "$1")"
case "$2/$(uname -m)" in linux-x64/x86_64|linux-arm64/aarch64) ;; *) exit 1 ;; esac
component=$3
mode=$4
destination="$PWD/$5"
recipe="$PWD/$6"
driver="$PWD/$7"
runner="$PWD/$8"
case "$component" in
    jit) unit=jit/abi.cpp; library=jit/libclrjit.so ;;
    coreclr) unit=vm/array.cpp; library=dlls/mscoree/coreclr/libcoreclr.so ;;
    *) exit 1 ;;
esac
case "$mode" in
    project)
        source "$(dirname "$0")/scratch.sh"
        # Hash the declared plan path, never the worker-specific execution root.
        key=$(printf '%s' "$5" | sha256sum)
        scratch=$(claim_scratch "$component-$2-${key:0:16}")
        trap 'release_scratch "$scratch"' EXIT
        ;;
    reference)
        scratch=$(mktemp -d)
        trap 'rm -rf "$scratch"' EXIT
        ;;
    *) exit 1 ;;
esac
mkdir "$scratch/source"
shared=(src/runtime/eng/{common/native,native})
if [[ $component == coreclr ]]; then shared+=(src/runtime/docs/design/datacontracts/data); fi
tar --no-same-owner -xkf "$9" -C "$scratch/source" "${shared[@]}"
tar --no-same-owner -xkf "${10}" -C "$scratch/source" src/runtime/src/{native,coreclr}
shift 10
if [[ $component == coreclr ]]; then
    tar --no-same-owner -xkf "$1" -C "$scratch/source" .dotnet
    shift
fi
if [[ $# == 1 ]]; then replacement="$PWD/$1"; fi
export HOME="$scratch" TMPDIR="$scratch"
cd -P "$scratch/source"
source "$recipe" --version-only
if [[ -n ${replacement:-} ]]; then cp "$replacement" "src/coreclr/$unit"; fi
obj=artifacts/obj/coreclr/linux.$arch.Release
flags=(-cmakeargs "-DCLR_DOTNET_RID=linux-$arch")
if [[ $component == coreclr ]]; then
    # Generate the runtime data descriptors from the pinned tool sources.
    # The prepared bootstrap SDK already supplies System.CommandLine.
    export DOTNET_ROOT="$root/.dotnet" DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
    export DOTNET_GENERATE_ASPNET_CERTIFICATE=false DOTNET_PROCESSOR_COUNT=2
    mkdir -p "$scratch/cdac/empty"
    cp -R src/coreclr/tools/cdac-build-tool/{*.cs,JsonConverter} "$scratch/cdac/"
    cat > "$scratch/cdac/cdac-build-tool.csproj" <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="System.CommandLine" HintPath="$(MSBuildToolsPath)/System.CommandLine.dll" />
  </ItemGroup>
</Project>
EOF
    cdac="$PWD/artifacts/bin/coreclr/linux.$arch.Release/cdac-build-tool"
    "$DOTNET_ROOT/dotnet" build "$scratch/cdac/cdac-build-tool.csproj" -c Release \
        --disable-build-servers --source "$scratch/cdac/empty" -p:NuGetAudit=false -o "$cdac"
    flags+=(-cmakeargs "-DCLR_DOTNET_HOST_PATH='$DOTNET_ROOT/dotnet'"
            -cmakeargs "-DCDAC_BUILD_TOOL_BINARY_PATH=$cdac/cdac-build-tool.dll")
fi
if [[ $mode == project ]]; then
    # PCH validation must survive Bazel restaging the headers at different mtimes.
    export CXXFLAGS="$CXXFLAGS -Xclang -fno-pch-timestamp"
fi
./src/coreclr/build-runtime.sh "-$arch" -release -portablebuild=false -keepnativesymbols \
    -os linux -ninja -targetrid "debian.13-$arch" "${flags[@]}" \
    -cmakeargs "-DFEATURE_DYNAMIC_CODE_COMPILED=1" -cmakeargs "-DCLI_CMAKE_COMMIT_HASH=$revision" \
    -numproc 2 -configureonly
if [[ $mode == project ]]; then
    "$driver" "$runner" coreclr-plan project "$root" "$obj" "$library" "$unit" "$destination"
else
    ninja -C "$obj" -j2 "$library"
    cp "$obj/$library" "$destination"
fi
