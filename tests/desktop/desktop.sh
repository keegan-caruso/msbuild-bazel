#!/usr/bin/env bash
# Bazel supplies the pinned inputs. VS build.cmd and nested Bazel need a fresh Windows checkout.
set -euo pipefail
# rules_shell's Bash launcher initializes runfiles.bash for trees and manifests.
framework=$1 revision=$2 version=$3
if [[ -n ${DESKTOP_ROOT:-} ]]; then
    root=$(cygpath -am "$DESKTOP_ROOT")
    mkdir "$root"
else
    root=$(mktemp -d)
    root=$(cygpath -am "$root")
fi
src=$root/src out=$root/evidence
echo "Desktop evidence: $out"
mkdir "$out"
exec > >(tee "$out/setup.log") 2>&1
echo "Image ${ImageOS:-local} ${ImageVersion:-local}, $framework $revision" | tee "$out/image.txt"
tar_exe=$(cygpath -u "$WINDIR")/System32/tar.exe
# The upstream build installs additional runtimes, so keep Bazel's SDK immutable.
sdk_host=$(rlocation "$4")
driver=$(rlocation "$5/Desktop.dll")
[[ -f "$sdk_host" && -f "$driver" ]] || { echo "Missing desktop SDK or driver runfile" >&2; exit 1; }
sdk_host=$(cygpath -au "$sdk_host")
driver=$(cygpath -au "$driver")
cp -RL "${sdk_host%/*}" "$root/sdk"
cp -RL "${driver%/*}" "$root/bin"
shift 5
git init -q "$src"
git -C "$src" config core.longpaths true
git -C "$src" config core.autocrlf false
git -C "$src" remote add origin "https://github.com/dotnet/$framework.git"
git -C "$src" fetch -q --depth 1 origin "$revision"
git -C "$src" checkout -q --detach "$revision"
for input; do
    name=${input%%=*}
    file=$(rlocation "${input#*=}")
    if [[ $name == */* ]]; then
        dest="$src/.tools/native/bin/$name"
        mkdir -p "$dest"
        "$tar_exe" -xf "$file" -C "$dest"
    else
        mapping=$(<"$file")
        printf '%s\n' "${mapping//@@DESKTOP_ROOT@@/"$root"}" > "$root/$name.json"
    fi
done
cd "$src"
export DOTNET_ROOT="$root/sdk" DOTNET_GLOBAL_INSTALL_DIR="$root/sdk" NUGET_PACKAGES="$root/packages"
export DOTNET_CLI_HOME="$root/home" DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
# Use the Windows tar executable for upstream runtime installation.
vswhere='/c/Program Files (x86)/Microsoft Visual Studio/Installer/vswhere.exe'
vs=$(cygpath -u "$("$vswhere" -latest -products '*' -requires Microsoft.Component.MSBuild -property installationPath | tr -d '\r')")
export PATH="$(cygpath -u "$DOTNET_ROOT"):${tar_exe%/*}:$vs/Common7/IDE/CommonExtensions/Microsoft/CMake/CMake/bin:$PATH"
"$vs/MSBuild/Current/Bin/MSBuild.exe" -nologo -version
cmake.exe --version
ls "$vs/VC/Tools/MSVC"
config=WinForms.vsconfig
[[ $framework != wpf ]] || config=Documentation/wpf.vsconfig
while read -r component; do
    [[ -n $("$vswhere" -latest -products '*' -requires "$component" -property installationPath) ]] ||
        echo "Missing Visual Studio component ID $component" >&2
done < <(sed -n 's/^[[:space:]]*"\([^"]*\)"[[:space:]]*,*[[:space:]]*$/\1/p' "$config")
[[ $(dotnet --version) == "$version" ]]

verify() { dotnet "$root/bin/Desktop.dll" "$framework" "$@" ; }
verify control 2>&1 | tee "$out/build.log"
dotnet --list-runtimes > "$out/runtimes.txt"
[[ ${DESKTOP_GRAPH:-false} == true ]] || exit 0

git -c core.eol=lf archive HEAD -o "$root/source.tar"
USE_BAZEL_VERSION=$(cat "$BUILD_WORKSPACE_DIRECTORY/.bazelversion")
export USE_BAZEL_VERSION
bazelisk="${RULES_MSBUILD_BAZELISK:-bazelisk.exe}"
# Pass Bazel labels and native paths unchanged through Git Bash.
export MSYS2_ARG_CONV_EXCL='*'
graph() (
    set -e
    name=$1 index=$2
    work=$root/g$index result=$out/$name
    mkdir "$work" "$result"
    cd "$work"
    "$tar_exe" -xf "$root/source.tar"
    cat > MODULE.bazel <<MODULE
module(name = "desktop")
bazel_dep(name = "rules_msbuild", version = "0.0.0")
local_path_override(module_name = "rules_msbuild", path = "$(cygpath -m "$BUILD_WORKSPACE_DIRECTORY")")
dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
dotnet.sdk(name = "dotnet", version = "$version", platforms = ["win-x64"])
use_repo(dotnet, "dotnet")
register_toolchains("@dotnet//:all")
MODULE
    if [[ $framework == winforms ]]; then
        cat > Desktop.slnx <<'SLN'
<Solution>
  <Project Path="src/System.Drawing/src/System.Drawing.Facade.csproj" />
  <Project Path="src/Microsoft.VisualBasic/src/Microsoft.VisualBasic.Facade.csproj" />
  <Project Path="src/System.Windows.Forms/System.Windows.Forms.csproj" />
</Solution>
SLN
        selection=(--solution Desktop.slnx) target=//:workspace
    else
        selection=(--project "src/Microsoft.DotNet.Wpf/src/$name/$name.csproj") target=//:app
    fi
    mapping=$name
    [[ $name != PresentationCore && $name != PresentationFramework ]] || mapping=WindowsBase
    # Init works on a writable copy. Bazel outputs have the Windows read-only attribute.
    cat "$root/$mapping.json" > mappings.json
    bazel=("$bazelisk" --ignore_all_rc_files "--output_base=$root/b$index")
    trap '"${bazel[@]}" shutdown' EXIT
    if ! "${bazel[@]}" run @rules_msbuild//:init --jobs=2 -- "${selection[@]}" --mappings mappings.json 2>&1 | tee "$result/init.log"; then
        [[ $mapping != "$name" ]] && grep -F "DirectWriteForwarder.vcxproj' could not be loaded when referenced by" "$result/init.log"
        exit $?
    fi
    [[ $mapping == "$name" ]] || { echo "Unexpected native graph success for $name" >&2; exit 1; }
    cp graph.generated.json nuget.lock.json MODULE.bazel.lock "$result"
    "${bazel[@]}" build "$target" --jobs=2 2>&1 | tee "$result/build.log"
    "${bazel[@]}" build "$target" --jobs=2 "--execution_log_json_file=$result/warm.json" 2>&1 | tee "$result/warm.log"
    "${bazel[@]}" run //:sync --jobs=2 -- --check 2>&1 | tee "$result/check.log"
    verify "$name" "$work/bazel-bin/graph.graph/workspace/artifacts/bin"
)
if [[ $framework == winforms ]]; then
    graph System.Windows.Forms 1
else
    graph WindowsBase 2
    graph PresentationBuildTasks 3
    graph PresentationCore 4
    graph PresentationFramework 5
fi
