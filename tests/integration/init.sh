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
bazel run //:app > "$TEST_TMPDIR/app.log"
assert_contains "$TEST_TMPDIR/app.log" 'Hello from MSBuild and Bazel'
bazel test //:tests --test_output=errors
rm BUILD.bazel graph.generated.bzl graph.generated.json
bazel run @rules_msbuild//:init -- --project Library/Library.csproj
assert_contains BUILD.bazel 'library = True'
bazel build //:app
