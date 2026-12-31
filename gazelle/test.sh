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
EOF

cat > BUILD.bazel <<'EOF'
# gazelle:exclude vendor
# gazelle:msbuild_publish true

load("@rules_msbuild_gazelle//:defs.bzl", "msbuild_gazelle")
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_nuget_package")

msbuild_gazelle(name = "gazelle", sdk_packages = [":traversal"])
EOF
sed -n '/^msbuild_nuget_package(/p' "$fixture/BUILD.bazel.in" >>BUILD.bazel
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

# Leave a failed workspace intact for diagnosis.
"$bazelisk" clean --expunge
cd "$root"
rm -rf -- "$work"
