#!/usr/bin/env bash
set -euo pipefail
source "$TEST_SRCDIR/$TEST_WORKSPACE/tests/integration/common.sh"
case "$SDK_TEST_RID" in
    win-*)
        export MSYS2_ARG_CONV_EXCL='//;@'
        sed -i "/global_json = /a\    platforms = [\"$SDK_TEST_RID\"]," MODULE.bazel
        ;;
esac
bazel run //:sync -- --check
bazel run //:app > "$TEST_TMPDIR/app.log"
assert_contains "$TEST_TMPDIR/app.log" 'Hello from MSBuild and Bazel'
bazel test //:tests --test_output=errors
bazel run //:sync -- --check
echo 'PASS: committed quickstart sync/check, run and test'

# The compact form uses the same graph, including its first sync.
cat > BUILD.bazel <<'BZL'
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_app")
exports_files(["global.json"])
msbuild_app(name = "app", project = "App/App.csproj", tests = ["Tests/Tests.csproj"], mappings = "sources.json")
BZL
echo '{"projects":{"Library/Library.csproj":{"compileGlobs":["Library/*.cs"]}}}' > sources.json
bazel run //:sync
cat > BUILD.bazel <<'BZL'
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_app")
load(":graph.generated.bzl", "app_graph")
exports_files(["global.json"])
msbuild_app(name = "app", project = "App/App.csproj", tests = ["Tests/Tests.csproj"], graph = app_graph, mappings = "sources.json")
BZL
printf 'public class Added { public const string Value = "new source"; }\n' > Library/Added.cs
printf 'System.Console.WriteLine(Added.Value);\n' > App/Program.cs
bazel run //:app > "$TEST_TMPDIR/new.log"
assert_contains "$TEST_TMPDIR/new.log" 'new source'
bazel test //:tests --test_output=errors
bazel build //:publish
test -f bazel-bin/publish.layout/App.dll
rm Library/Added.cs
bazel run //:sync -- --check
echo 'public class Explicit {}' > App/Explicit.cs
if bazel run //:sync -- --check > "$TEST_TMPDIR/stale.log" 2>&1; then exit 1; fi
assert_contains "$TEST_TMPDIR/stale.log" 'Added App/Explicit.cs'
assert_contains "$TEST_TMPDIR/stale.log" 'bazel run //:sync'

# Library roots export layouts and multiple executables share a test suite.
printf 'return 0;\n' > App/Program.cs
cat > BUILD.bazel <<'BZL'
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_app")
load(":graph.generated.bzl", "app_graph")
exports_files(["global.json"])
msbuild_app(name = "lib", project = "Library/Library.csproj", library = True, tests = ["Tests/Tests.csproj", "App/App.csproj"], graph = app_graph)
BZL
bazel run //:sync
bazel build //:lib
test -f bazel-bin/lib.layout/Library.dll
bazel test //:tests --test_output=errors
