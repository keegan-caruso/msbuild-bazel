#!/usr/bin/env bash
set -euo pipefail
source "$TEST_SRCDIR/$TEST_WORKSPACE/tests/integration/common.sh"

# The initial SDK registration cannot use a label in a package that doesn't exist yet.
cp MODULE.bazel "$TEST_TMPDIR/with-global"
sed "s/global_json = .*/version = \"11.0.100\", platforms = [\"$SDK_TEST_RID\"],/" "$TEST_TMPDIR/with-global" > MODULE.bazel
rm graph.generated.bzl graph.generated.json
reject() {
    local message=$1
    shift
    if bazel run @rules_msbuild//:init -- "$@" > "$TEST_TMPDIR/error" 2>&1; then
        echo "Unexpected init success"
        exit 1
    fi
    assert_contains "$TEST_TMPDIR/error" "$message"
}
reject 'Refusing to replace BUILD.bazel'
test ! -e graph.generated.json
rm BUILD.bazel
reject 'safe relative input' --project ../Outside.csproj
reject 'safe relative input' --mappings ../mappings.json
reject 'Specify --mappings once' --mappings a.json --mappings b.json
echo '{"entryProperties":{"Missing.csproj":{"TargetFrameworks":"net11.0"}}}' > mappings.json
reject 'Entry properties require a selected graph root' --mappings mappings.json
rm mappings.json
cp global.json "$TEST_TMPDIR/global"
sed 's/11.0.100/11.0.101/' "$TEST_TMPDIR/global" > global.json
reject 'global.json requests 11.0.101'
cp "$TEST_TMPDIR/global" global.json
mkdir -p obj
echo broken > obj/Ignore.csproj
cp App/App.csproj App/Second.csproj
reject 'Select an entry'
rm App/Second.csproj
bazel run @rules_msbuild//:init
assert_contains BUILD.bazel 'exports_files(["global.json"])'
assert_contains BUILD.bazel 'Tests/Tests.csproj'
reject 'Refusing to replace graph.generated.json'
bazel run //:sync -- --check
if [[ $SDK_TEST_RID != win-* ]]; then
    export RULES_MSBUILD_EXPLAIN_DIR="$scratch/history"
    export RULES_MSBUILD_BAZEL="$scratch/nested"
    cat > "$scratch/nested" <<SCRIPT
#!/usr/bin/env bash
exec "$BIT_BAZEL_BINARY" --nosystem_rc --nohome_rc --noworkspace_rc "--output_base=$scratch/bazel" "\$@"
SCRIPT
    chmod +x "$scratch/nested"
    bazel run //:explain > "$scratch/first"
    assert_contains "$scratch/first" 'MSBuildGraph //:graph'
    bazel run //:explain > "$scratch/warm"
    assert_contains "$scratch/warm" 'No recorded actions'
    echo '// explain' >> Library/Message.cs
    bazel run //:explain > "$scratch/edited"
    assert_contains "$scratch/edited" 'changed Library/Message.cs'
    echo '{"targetLabel":"//:graph","mnemonic":"MSBuildGraph","runner":"remote","cacheHit":true,"listedOutputs":["out"],"inputs":[],"commandArgs":["secret"]}' > "$scratch/hit"
    bazel run //:explain -- "$scratch/hit" "$scratch/hit" > "$scratch/result"
    assert_contains "$scratch/result" 'cache hit (remote)'
    bazel run //:profile -- "$scratch/hit" > "$scratch/summary"
    assert_contains "$scratch/summary" 'Recorded actions 1, cache hits 1'
    assert_contains "$scratch/summary" 'unknown  1 x MSBuildGraph'
    echo '// profile' >> Library/Message.cs
    bazel run //:profile > "$scratch/live"
    assert_contains "$scratch/live" 'Build elapsed'
    assert_contains "$scratch/live" '1 x MSBuildGraph  executed'
    if grep -q secret "$scratch/summary" "$scratch/result" "$scratch/history/"*.json; then exit 1; fi
    cat > "$scratch/maintenance" <<SCRIPT
#!/usr/bin/env bash
exec "$BIT_BAZEL_BINARY" --nosystem_rc --nohome_rc --noworkspace_rc "\$@"
SCRIPT
    chmod +x "$scratch/maintenance"
    export RULES_MSBUILD_BAZEL="$scratch/maintenance"
    echo '# stale' >> graph.generated.bzl
    cp graph.generated.bzl "$scratch/stale"
    if bazel run //:update -- --check > "$scratch/check" 2>&1; then exit 1; fi
    assert_contains "$scratch/check" 'Stale workspace'
    cmp graph.generated.bzl "$scratch/stale"
    bazel run //:update
    cp "$TEST_TMPDIR/with-global" MODULE.bazel
    cp global.json "$scratch/before"
    cp graph.generated.json "$scratch/before-graph"
    if bazel run //:upgrade -- --sdk invalid > "$scratch/invalid" 2>&1; then exit 1; fi
    assert_contains "$scratch/invalid" 'valid --sdk'
    cmp global.json "$scratch/before"
    cmp graph.generated.json "$scratch/before-graph"
    bazel run //:upgrade -- --sdk 11.0.100
    cmp global.json "$scratch/before"
    cat > "$scratch/failing" <<'SCRIPT'
#!/usr/bin/env bash
echo '# partial' >> graph.generated.bzl
exit 1
SCRIPT
    chmod +x "$scratch/failing"
    cp graph.generated.bzl "$scratch/before-bzl"
    if RULES_MSBUILD_BAZEL="$scratch/failing" bazel run //:upgrade -- --sdk 11.0.101 > "$scratch/rollback" 2>&1; then exit 1; fi
    assert_contains "$scratch/rollback" 'No workspace files published'
    cmp global.json "$scratch/before"
    cmp graph.generated.bzl "$scratch/before-bzl"
    sed "s/global_json = .*/version = \"11.0.100\", platforms = [\"$SDK_TEST_RID\"],/" "$TEST_TMPDIR/with-global" > MODULE.bazel
    bazel run //:sync -- --check
fi
bazel run //:app > "$TEST_TMPDIR/app.log"
assert_contains "$TEST_TMPDIR/app.log" 'Hello from MSBuild and Bazel'
bazel test //:tests --test_output=errors
rm BUILD.bazel graph.generated.bzl graph.generated.json
bazel run @rules_msbuild//:init -- --project Library/Library.csproj
assert_contains BUILD.bazel 'library = True'
bazel build //:app
rm BUILD.bazel graph.generated.bzl graph.generated.json
cp -R App Worker
mv Worker/App.csproj Worker/Worker.csproj
bazel run @rules_msbuild//:init -- --workspace
bazel run //:sync -- --check
bazel build //:workspace //:library //:app_publish //:worker_publish
if [[ $SDK_TEST_RID != win-* ]]; then
    cp -R Tests Extra.Tests
    mv Extra.Tests/Tests.csproj Extra.Tests/Extra.Tests.csproj
    bazel run //:update
    assert_contains BUILD.bazel 'Extra.Tests/Extra.Tests.csproj'
    bazel test //:extra_tests
    mv Extra.Tests "$scratch/removed"
    bazel run //:update
    if grep -q Extra.Tests BUILD.bazel; then exit 1; fi
    cp BUILD.bazel "$scratch/generated"
    echo '# local edit' >> BUILD.bazel
    if bazel run //:update > "$scratch/manual" 2>&1; then exit 1; fi
    assert_contains "$scratch/manual" 'Edited BUILD.bazel'
    assert_contains BUILD.bazel '# local edit'
    cp "$scratch/generated" BUILD.bazel
fi
bazel run //:worker > "$TEST_TMPDIR/worker.log"
assert_contains "$TEST_TMPDIR/worker.log" 'Hello from MSBuild and Bazel'
bazel test //:tests --test_output=errors
rm BUILD.bazel graph.generated.bzl graph.generated.json
echo '<Solution><Project Path="App/App.csproj" /><Project Path="Worker/Worker.csproj" /></Solution>' > sample.slnx
bazel run @rules_msbuild//:init -- --solution sample.slnx
assert_contains BUILD.bazel 'Worker/Worker.csproj'
if grep -q 'Tests/Tests.csproj' BUILD.bazel; then exit 1; fi
bazel build //:workspace
rm -r Worker

if [[ $SDK_TEST_RID != win-* ]]; then
    rm BUILD.bazel graph.generated.bzl graph.generated.json
    sed 's|</Project>|<ItemGroup><PackageReference Include="Newtonsoft.Json" /></ItemGroup></Project>|' Library/Library.csproj > "$scratch/project"
    cp "$scratch/project" Library/Library.csproj
    echo '<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageVersion Include="Newtonsoft.Json" Version="13.0.3" /></ItemGroup></Project>' > Directory.Packages.props
    reject 'authored root NuGet.Config'
    echo '<configuration><packageSources><clear/><add key="nuget.org" value="https://api.nuget.org/v3/index.json"/></packageSources></configuration>' > NuGet.Config
    # Exercise reviewed custom targets, evaluation-only items and properties
    # throughout discovery, package resolution, offline Sync and Update.
    echo '<Project><Target Name="CheckContract" BeforeTargets="CoreCompile"><Error Condition="&apos;$(NBGV_CacheMode)&apos; != &apos;None&apos;" Text="Missing mapped property"/></Target></Project>' > Directory.Build.targets
    sed 's|</Project>|<ItemGroup><Folder Include="Properties/" /></ItemGroup></Project>|' Library/Library.csproj > "$scratch/project"
    cp "$scratch/project" Library/Library.csproj
    if command -v sha256sum >/dev/null; then
        digest=$(sha256sum Directory.Build.targets)
    else
        digest=$(shasum -a 256 Directory.Build.targets)
    fi
    digest=${digest%% *}
    echo '1' > version.json
    cat > mappings.json <<MAP
{"projectDefaults":{"properties":{"NBGV_CacheMode":"None"},"documents":{"Directory.Build.targets":{"sha256":"$digest","targets":["CheckContract"],"inputs":["version.json"]}}},"projects":{"Library/Library.csproj":{"evaluationItems":["Folder"]}}}
MAP
    echo '<!-- changed -->' >> Directory.Build.targets
    reject 'Custom document contract changed' --mappings mappings.json
    test ! -e nuget.lock.json
    test ! -e BUILD.bazel
    sed '$d' Directory.Build.targets > "$scratch/target"
    cp "$scratch/target" Directory.Build.targets
    bazel run @rules_msbuild//:init -- --mappings mappings.json
    assert_contains BUILD.bazel 'mappings = "mappings.json"'
    assert_contains graph.generated.json '"version.json"'
    assert_contains nuget.lock.json '"NBGV_CacheMode"'
    assert_contains MODULE.bazel 'nuget.lock('
    assert_contains BUILD.bazel '@nuget//:packages'
    test -s Library/packages.lock.json
    test -s nuget.lock.json
    bazel run //:sync -- --check
    bazel run //:app
    bazel test //:tests
fi
if [[ $SDK_TEST_RID != win-* ]]; then
    sed 's/13.0.3/13.0.2/' Directory.Packages.props > "$scratch/versions"
    cp "$scratch/versions" Directory.Packages.props
    bazel run //:update
    assert_contains Library/packages.lock.json '13.0.2'
    bazel run //:sync -- --check
fi
