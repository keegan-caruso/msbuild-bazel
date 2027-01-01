#!/usr/bin/env bash
# Exercise the published macros from an independent Bzlmod workspace.
set -euo pipefail

root=$(cd "$(dirname "$0")/.." && pwd -P)
bazelisk=${RULES_MSBUILD_BAZELISK:-bazelisk}
command -v jq >/dev/null
work=$(mktemp -d "${TMPDIR:-/tmp}/msbuild-gazelle.XXXXXXXX")
work=$(cd "$work" && pwd -P)
echo "Fixture: $work"
cd "$work"
cp "$root/.bazelversion" .
run() { "$bazelisk" "$1" --jobs=3 "${@:2}"; }

# Reuse the pinned Traversal archive and package from the core integration fixture.
fixture=$root/tests/integration/fixtures/traversal
cp "$fixture/global.json" .
cp "$fixture/MODULE.bazel" .
cat >>MODULE.bazel <<EOF

bazel_dep(name = "rules_msbuild", version = "0.1.0")
bazel_dep(name = "rules_msbuild_gazelle", version = "0.1.0")
local_path_override(module_name = "rules_msbuild", path = "$root")
local_path_override(module_name = "rules_msbuild_gazelle", path = "$root/gazelle")

dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
dotnet.sdk(version = "11.0.101")
use_repo(dotnet, "dotnet")
EOF

cat > BUILD.bazel <<'EOF'
# gazelle:exclude vendor
# gazelle:msbuild_publish true

load("@rules_msbuild_gazelle//:defs.bzl", "msbuild_gazelle")
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_nuget_package")

msbuild_gazelle(name = "gazelle", sdk_packages = [":traversal"])
EOF
sed -n '/^msbuild_nuget_package(/p' "$fixture/BUILD.bazel.in" >>BUILD.bazel
sed 's/msbuild_publish true/msbuild_layout per_project/' BUILD.bazel >per-project.in
# Reserved runner arguments should fail before the nested macro call.
echo 'msbuild_gazelle(name = "custom", env = {})' >>BUILD.bazel
if run build //:custom >diagnostic.log 2>&1; then exit 1; fi
grep -Fq 'msbuild_gazelle sets env internally' diagnostic.log
sed '/name = "custom"/d' BUILD.bazel >changed
mv changed BUILD.bazel
mkdir App Library Tests Skip vendor
echo invalid >vendor/Bad.csproj
cat >dirs.proj <<'EOF'
<Project Sdk="Microsoft.Build.Traversal">
  <ItemGroup>
    <ProjectReference Include="**/*.csproj" Exclude="Skip/**" Condition="'$(Configuration)' == 'Release' And Exists('App/App.csproj')" />
    <ProjectReference Include="Missing.csproj" Condition="'$(Configuration)' == 'Debug'" />
  </ItemGroup>
</Project>
EOF
cat >Custom.props <<'EOF'
<Project>
  <PropertyGroup Condition="Exists('$(MSBuildThisFileDirectory)Custom.tag')">
    <OutputPath>../custom/app/</OutputPath>
  </PropertyGroup>
</Project>
EOF
touch Custom.tag
echo '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>' >Library/Library.csproj
cp Library/Library.csproj Skip/Skip.csproj
echo 'public static class Message { public static int Read() => 42; }' >Library/Message.cs
cat >App/App.csproj <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <Import Project="$([MSBuild]::GetPathOfFileAbove('Custom.props'))" />
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework></PropertyGroup>
  <ItemGroup><ProjectReference Include="../Library/Library.csproj" /></ItemGroup>
</Project>
EOF
echo 'System.Console.WriteLine(Api.Value); public static class Api { public static int Value => Message.Read(); }' >App/Program.cs
cat >Tests/Tests.csproj <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework></PropertyGroup>
  <ItemGroup><ProjectReference Include="../App/App.csproj" /></ItemGroup>
</Project>
EOF
echo 'return Api.Value == 42 ? 0 : 1;' >Tests/Program.cs

run run //:gazelle
grep -Fq '"Custom.tag"' BUILD.bazel
grep -Fq 'output_path = "custom/app/net11.0"' BUILD.bazel
if grep -Eq 'Skip/|vendor/|dirs.proj' BUILD.bazel; then exit 1; fi
run run //:gazelle -- --mode=diff
run build //:library //:app_publish
run run //:app | grep -x 42
run test //:tests --test_output=errors

# A changed implementation reaches the app without recompiling it.
sed 's/42/43/' Library/Message.cs >changed
mv changed Library/Message.cs
run run //:app --execution_log_json_file="$work/edit.json" | grep -x 43
jq -es '[.[] | select(.mnemonic == "MSBuildGraph") | .targetLabel] == ["//:library_graph"]' edit.json
sed 's/43/42/' Library/Message.cs >changed
mv changed Library/Message.cs

# A protected source list resists discovery. Extra attributes survive a mode change.
touch Library/Additional.cs
sed -e '/srcs = \["Library\/Message.cs"\],/s/$/  # keep/' \
    -e '/name = "library",/a\
    tags = ["manual-marker"],
' BUILD.bazel >changed
mv changed BUILD.bazel
run run //:gazelle
grep -Eq 'srcs = \["Library/Message.cs"\], +# keep' BUILD.bazel
grep -Fq 'manual-marker' BUILD.bazel
run run //:gazelle -- --mode=diff

# A failed inspection must not rewrite even a partially valid workspace.
echo '# gazelle:exclude Custom.tag' >>BUILD.bazel
cp BUILD.bazel before
if run run //:gazelle >diagnostic.log 2>&1; then exit 1; fi
grep -Fq 'unsupported-probe' diagnostic.log
cmp before BUILD.bazel
sed -e '/gazelle:exclude Custom.tag/d' -e 's/ *# keep//' \
    -e 's/msbuild_publish true/msbuild_mode whole/' BUILD.bazel >changed
mv changed BUILD.bazel
run run //:gazelle
grep -Fq 'manual-marker' BUILD.bazel
grep -Fq 'Library/Additional.cs' BUILD.bazel
if grep -Eq 'app_publish|publish_contract|publish_graph' BUILD.bazel; then exit 1; fi
run run //:gazelle -- --mode=diff
run test //:tests --test_output=errors
run run //:app | grep -x 42

# Changing the contract configuration must also change Traversal selection.
sed -e '/name = "contract",/a\
    configuration = "Debug",
' BUILD.bazel >changed
mv changed BUILD.bazel
sed -e 's/Include="Missing.csproj"/Include="Skip\/Skip.csproj;Library\/Library.csproj"/' dirs.proj >changed
mv changed dirs.proj
run run //:gazelle
grep -Fq 'Skip/Skip.csproj' BUILD.bazel
if grep -Fq 'App/App.csproj' BUILD.bazel; then exit 1; fi
run run //:gazelle -- --mode=diff
run build //:skip

# Start with the original runner and put the library below a shared props file.
cp per-project.in BUILD.bazel
mkdir -p src eng/props
echo '<Project />' >eng/props/Common.props
echo 'exports_files(srcs = ["props/Common.props"], visibility = ["//:__subpackages__"])' >eng/BUILD.bazel
mv Library src/
mkdir src/Library/Extra
echo 'public class Nested {}' >src/Library/Extra/Nested.cs
echo 'filegroup(name = "manual")' >src/Library/Extra/BUILD.bazel
sed 's|/Library/Library.csproj|/src/Library/Library.csproj|' App/App.csproj >changed
mv changed App/App.csproj
echo '<Project><Import Project="../eng/props/Common.props" /></Project>' >src/Directory.Build.props
echo '<Project />' >Directory.Packages.props
echo 'System.Console.WriteLine(Api.Value);' >Tests/Program.cs
run run //:gazelle
grep -Fq 'exports_files(' BUILD.bazel
grep -Fq 'exports_files(' src/BUILD.bazel
grep -Fq '"//:global.json"' src/Library/BUILD.bazel
grep -Fq '"//:Directory.Packages.props"' src/Library/BUILD.bazel
grep -Fq '"//src:Directory.Build.props"' src/Library/BUILD.bazel
grep -Fq '"//src/Library/Extra:Nested.cs"' src/Library/BUILD.bazel
grep -Fq 'name = "manual"' src/Library/Extra/BUILD.bazel
grep -Fq '"//src/Library:library"' App/BUILD.bazel
grep -Fq '"//App:app"' Tests/BUILD.bazel
test ! -e Skip/BUILD.bazel
test ! -e eng/props/BUILD.bazel
grep -Fq '"//eng:props/Common.props"' src/Library/BUILD.bazel
test "$(grep -c 'exports_files(' eng/BUILD.bazel)" -eq 1
run run //:gazelle -- --mode=diff
grep -Fq 'name = "library_contract"' src/Library/BUILD.bazel
grep -Fq 'contract = ":library_contract"' src/Library/BUILD.bazel
run build //src/Library:library
run run //App:app | grep -x 42
run test //Tests:tests --test_output=errors
grep -x 42 bazel-testlogs/Tests/tests/test.log

# The changed assembly must rerun the test without recompiling either consumer.
sed 's/42/44/' src/Library/Message.cs >changed
mv changed src/Library/Message.cs
run test //Tests:tests --test_output=errors --execution_log_json_file="$work/project-edit.json"
grep -x 44 bazel-testlogs/Tests/tests/test.log
jq -es '([.[] | select(.mnemonic == "MSBuildGraph") | .targetLabel] == ["//src/Library:library_graph"]) and
    any(.[]; .mnemonic == "TestRunner" and .targetLabel == "//Tests:tests")' project-edit.json
run run //App:app | grep -x 44

# Preserve a protected attribute in a generated subpackage.
touch App/Additional.cs
sed '/srcs = \["Program.cs"\],/s/$/  # keep/' App/BUILD.bazel >changed
mv changed App/BUILD.bazel
run run //:gazelle
grep -Eq 'srcs = \["Program.cs"\], +# keep' App/BUILD.bazel
run run //:gazelle -- --mode=diff

# A kept custom contract replaces the generated one. The kept source label
# still needs its export after the import is removed.
sed -e '/^    contract = ":app_contract",/s/:app_contract",/:custom",  # keep/' \
    -e '/"\/\/:Custom.props",/s/$/  # keep/' App/BUILD.bazel >changed
mv changed App/BUILD.bazel
echo 'msbuild_contract(name = "custom", groups = [":app_group"], full_sync = True)' >>App/BUILD.bazel
sed '/<Import Project=/d' App/App.csproj >changed
mv changed App/App.csproj
run run //:gazelle
grep -Fq 'contract = ":custom"' App/BUILD.bazel
if grep -Fq 'name = "app_contract"' App/BUILD.bazel; then exit 1; fi
grep -Fq '"//:Custom.props"' App/BUILD.bazel
grep -Fq '"Custom.props"' BUILD.bazel
if grep -Fq '"Custom.tag"' BUILD.bazel; then exit 1; fi
run run //:gazelle -- --mode=diff
run run //App:app | grep -x 44

# A kept app still needs its shared export after narrowing the entry.
sed '/^msbuild_binary(/i\
# keep
' App/BUILD.bazel >changed
mv changed App/BUILD.bazel
echo '# gazelle:msbuild_entry src/Library/Library.csproj' >>BUILD.bazel
run run //:gazelle
grep -Fq '"Custom.props"' BUILD.bazel
run run //App:app | grep -x 44

# Drop keeps and imports. Retire generated rules and exports while keeping
# the library contract, handwritten target and local sources.
sed -e '/^# keep$/d' -e 's/ *# keep//' -e '/^msbuild_contract(/,/^)/d' App/BUILD.bazel >changed
mv changed App/BUILD.bazel
mv Directory.Packages.props unused.props
mv src/Directory.Build.props src/unused.props
run run //:gazelle
if grep -Eq 'Custom.props|Directory.Packages.props' BUILD.bazel ||
    grep -Eq 'full_sync|Directory.Build.props' src/Library/BUILD.bazel ||
    grep -Eq 'msbuild_binary|msbuild_test' App/BUILD.bazel Tests/BUILD.bazel; then exit 1; fi
grep -Fq 'name = "manual"' src/Library/Extra/BUILD.bazel
run run //:gazelle -- --mode=diff
grep -Fq 'name = "library_contract"' src/Library/BUILD.bazel
grep -Fq 'contract = ":library_contract"' src/Library/BUILD.bazel
run build //src/Library:library

# Changing the directive alone cannot undo existing package boundaries.
sed 's/msbuild_layout per_project/msbuild_layout root/' BUILD.bazel >changed
mv changed BUILD.bazel
cp BUILD.bazel before
if run run //:gazelle >diagnostic.log 2>&1; then exit 1; fi
grep -Fq 'crosses package' diagnostic.log
cmp before BUILD.bazel

# Reuse the SDK's pinned FSharp.Core archive and the language fixtures.
sed 's/"msbuild_nuget_package")/"msbuild_nuget_package", "msbuild_package_lock")/' per-project.in >BUILD.bazel
cat >>BUILD.bazel <<'EOF'
# gazelle:msbuild_entry Tests/Tests.csproj
# gazelle:msbuild_package_lock //:packages
EOF
sed -e '1d' -e '/^msbuild_sync(/,$d' -e 's|@dotnet//:layout|@dotnet//:files|' -e '/^msbuild_package_lock(/a\
    visibility = ["//:__subpackages__"],
' "$root/tests/source_sdk/fsharp/BUILD.bazel.in" >>BUILD.bazel
cp -R "$root/tests/source_sdk/fsharp/Library" FSharp
mkdir Basic
sed 's|net10.0</TargetFramework>|net11.0</TargetFramework><AssemblyName>BasicLibrary</AssemblyName>|' \
    "$root/tests/integration/fixtures/visual_basic/Library/Library.vbproj" >Basic/Library.vbproj
cp "$root"/tests/integration/fixtures/visual_basic/Library/*.vb Basic/
cat >Tests/Tests.csproj <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
  </PropertyGroup>
  <ItemGroup Condition="'$(TargetFramework)' == 'net11.0'">
    <Compile Include="Program.cs" />
    <ProjectReference Include="../FSharp/Library.fsproj" />
  </ItemGroup>
  <ItemGroup Condition="'$(TargetFramework)' == 'net11.0-windows'">
    <Compile Include="Other.cs" />
    <ProjectReference Include="../Basic/Library.vbproj" />
  </ItemGroup>
</Project>
EOF
echo 'System.Console.WriteLine(Arithmetic.increment(41));' >Tests/Program.cs
echo 'System.Console.WriteLine(Fixture.Library.Value());' >Tests/Other.cs
run run //:gazelle
grep -Fq 'frameworks = [' Tests/BUILD.bazel
grep -Fq '"//Basic:library"' Tests/BUILD.bazel
grep -Fq '"//FSharp:library"' Tests/BUILD.bazel
grep -Fq '"Other.cs"' Tests/BUILD.bazel
grep -Fq 'assembly_name = "BasicLibrary"' Basic/BUILD.bazel
grep -Fq '"Arithmetic.fsi"' FSharp/BUILD.bazel
run run //:gazelle -- --mode=diff
run build //FSharp:library //Basic:library
run test //Tests:tests --test_output=errors
grep -x 42 bazel-testlogs/Tests/tests/test.log

# The first framework controls the default launcher even after regeneration.
sed 's/net11.0;net11.0-windows/net11.0-windows;net11.0/' Tests/Tests.csproj >changed
mv changed Tests/Tests.csproj
run run //:gazelle
run run //:gazelle -- --mode=diff
run test //Tests:tests --test_output=errors
grep -x 1 bazel-testlogs/Tests/tests/test.log

# Leave a failed workspace intact for diagnosis.
"$bazelisk" clean --expunge
cd "$root"
rm -rf -- "$work"
