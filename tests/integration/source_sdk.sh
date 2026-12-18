#!/usr/bin/env bash
set -euo pipefail
source "$TEST_SRCDIR/$TEST_WORKSPACE/tests/integration/common.sh"

# Exercise Bzlmod and the generated BUILD file without building the VMR.
sed '/^dotnet = use_extension/,$d' MODULE.bazel > base.module
declare_sdk() {
    cat base.module - > MODULE.bazel <<MODULE
dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
dotnet.source_sdk(name = "dotnet", version = "$1", platforms = ["$2"])
${3:-}
use_repo(dotnet, "dotnet")
register_toolchains("@dotnet//:all")
MODULE
}
reject() {
    if bazel query @dotnet//:all > "$TEST_TMPDIR/query.log" 2>&1; then
        echo "Invalid declaration accepted" >&2
        exit 1
    fi
    assert_contains "$TEST_TMPDIR/query.log" "$1"
}
declare_sdk 11.0.100 linux-arm64
bazel query @dotnet//:all > "$TEST_TMPDIR/query.log"
for target in prepare archive sdk_registered sdk_native_runtime_registered; do
    assert_contains "$TEST_TMPDIR/query.log" "//:$target"
done
declare_sdk 10.0.100 linux-arm64
reject 'dotnet.source_sdk supports only'
declare_sdk 11.0.100 linux-x64
reject 'dotnet.source_sdk supports only'
declare_sdk 11.0.100 linux-arm64 'dotnet.source_sdk(name = "dotnet", version = "11.0.100")'
reject 'Duplicate SDK/runtime repository name'

# Check early host rejection without fetching inputs or starting a producer.
(
    uname() { echo unsupported; }
    if (source "$scratch/msbuild-bazel/msbuild/source_sdk/preflight.sh") > "$TEST_TMPDIR/preflight.log" 2>&1; then
        echo "Unsupported source SDK host accepted" >&2
        exit 1
    fi
    assert_contains "$TEST_TMPDIR/preflight.log" "Use native Ubuntu 26.04 ARM64."
)
