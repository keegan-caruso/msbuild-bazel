#!/usr/bin/env bash
set -euo pipefail
source "$TEST_SRCDIR/$TEST_WORKSPACE/tests/integration/common.sh"

# Exercise Bzlmod and the generated BUILD file without building the VMR.
sed '/^dotnet = use_extension/,$d' MODULE.bazel > base.module
declare_product() {
    cat base.module - > MODULE.bazel <<MODULE
dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
dotnet.source_$1(name = "dotnet", version = "$2", platforms = ["$3"]${5:-})
${4:-}
use_repo(dotnet, "dotnet")
MODULE
    if [[ $1 == sdk ]]; then
        echo 'register_toolchains("@dotnet//:all")' >> MODULE.bazel
    fi
}
reject() {
    if bazel query @dotnet//:all > "$TEST_TMPDIR/query.log" 2>&1; then
        echo "Invalid declaration accepted" >&2
        exit 1
    fi
    assert_contains "$TEST_TMPDIR/query.log" "$1"
}
declare_product sdk 11.0.100 linux-arm64
bazel query @dotnet//:all > "$TEST_TMPDIR/query.log"
for target in doctor prepare product layout archive sdk_registered sdk_native_runtime_registered; do
    assert_contains "$TEST_TMPDIR/query.log" "//:$target"
done
bazel query 'labels(product, @dotnet//:layout)' > "$TEST_TMPDIR/view.log"
assert_contains "$TEST_TMPDIR/view.log" "//:product"
bazel query 'labels(layout, @dotnet//:archive)' > "$TEST_TMPDIR/archive.log"
assert_contains "$TEST_TMPDIR/archive.log" "//:layout"
bazel query 'labels(stages, @dotnet//:product)' > "$TEST_TMPDIR/stages.log"
test ! -s "$TEST_TMPDIR/stages.log"
declare_product sdk 11.0.100 linux-arm64 '' ', split_fsharp = True'
reject 'split_fsharp requires components = True'
declare_product sdk 11.0.100 linux-arm64 '' ', components = True, split_fsharp = True'
bazel query 'attr(split_fsharp, 1, @dotnet//:product)' > "$TEST_TMPDIR/split.log"
assert_contains "$TEST_TMPDIR/split.log" '//:product'
declare_product sdk 11.0.100 linux-arm64 '' ', components = True'
bazel query 'labels(stages, @dotnet//:product)' > "$TEST_TMPDIR/stages.log"
for stage in runtime compiler; do
    assert_contains "$TEST_TMPDIR/stages.log" "//msbuild/source_sdk:$stage.sh"
done
# The unified declaration also defaults to the component producer, while
# explicit source_sdk keeps the reference build available.
unified_sdk() {
    cat base.module - > MODULE.bazel <<MODULE
dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
dotnet.sdk(name = "dotnet", $1)
use_repo(dotnet, "dotnet")
register_toolchains("@dotnet//:all")
MODULE
}
# The doctor requires no application SDK build. Never print rc values.
cat > "$TEST_TMPDIR/info" <<'INFO'
#!/usr/bin/env bash
test "$*" = "info --announce_rc output_base" || exit 1
echo "build --disk_cache=/private/path --remote_cache=https://secret.invalid" >&2
echo "$TEST_TMPDIR"
INFO
chmod +x "$TEST_TMPDIR/info"
unified_sdk "version = \"11.0.100\", platforms = [\"$SDK_TEST_RID\"]"
RULES_MSBUILD_BAZEL="$TEST_TMPDIR/info" bazel run @dotnet//:doctor > "$TEST_TMPDIR/doctor.log"
assert_contains "$TEST_TMPDIR/doctor.log" "SDK 11.0.100 (downloaded)"
assert_contains "$TEST_TMPDIR/doctor.log" "remote_cache option found"
if grep -E 'secret.invalid|private/path' "$TEST_TMPDIR/doctor.log"; then exit 1; fi
mkdir -p "$TEST_TMPDIR/execroot"
RULES_MSBUILD_BAZEL="$TEST_TMPDIR/info" bazel run @dotnet//:doctor -- --storage > "$TEST_TMPDIR/storage.log"
assert_contains "$TEST_TMPDIR/storage.log" "$TEST_TMPDIR/execroot"
if grep -E 'secret.invalid|private/path' "$TEST_TMPDIR/storage.log"; then exit 1; fi
unified_sdk 'source = True, global_json = "//:global.json"'
bazel query 'labels(stages, @dotnet//:product)' > "$TEST_TMPDIR/stages.log"
assert_contains "$TEST_TMPDIR/stages.log" "//msbuild/source_sdk:compiler.sh"
for source in True False; do
    unified_sdk "source = $source, version = \"11.0.100\", runtime = \"standalone\""
    bazel query @dotnet//:all > "$TEST_TMPDIR/query.log"
    for target in doctor runtime sdk_registered sdk_runtime_registered sdk_layout; do
        assert_contains "$TEST_TMPDIR/query.log" "//:$target"
    done
done
unified_sdk 'source = True, version = "10.0.100"'
reject 'requires SDK 11.0.100 and linux-arm64'
unified_sdk 'version = "11.0.100", runtime = "standalone", platforms = ["linux-x64"]'
reject 'requires SDK 11.0.100 and linux-arm64'
declare_product sdk 10.0.100 linux-arm64
reject 'dotnet.source_sdk supports only'
declare_product sdk 11.0.100 linux-x64
reject 'dotnet.source_sdk supports only'
declare_product sdk 11.0.100 linux-arm64 'dotnet.source_sdk(name = "dotnet", version = "11.0.100")'
reject 'Duplicate SDK/runtime repository name'

declare_product runtime 11.0.0 linux-arm64
bazel query @dotnet//:all > "$TEST_TMPDIR/query.log"
assert_contains "$TEST_TMPDIR/query.log" "//:runtime"
assert_contains "$TEST_TMPDIR/query.log" "//:runtime_package"
if grep -q '//:archive$' "$TEST_TMPDIR/query.log"; then
    echo "Runtime repository exposed an SDK archive" >&2
    exit 1
fi
if grep -q 'sdk_registered' "$TEST_TMPDIR/query.log"; then
    echo "Runtime repository exposed a compiler toolchain" >&2
    exit 1
fi
bazel query 'labels(sdk, @dotnet//:layout)' > "$TEST_TMPDIR/projection.log"
assert_contains "$TEST_TMPDIR/projection.log" "//:sdk_layout"
declare_product runtime 11.0.100 linux-arm64
reject 'dotnet.source_runtime supports only'
declare_product runtime 11.0.0 linux-x64
reject 'dotnet.source_runtime supports only'
declare_product runtime 11.0.0 linux-arm64 'dotnet.source_sdk(name = "dotnet", version = "11.0.100")'
reject 'Duplicate SDK/runtime repository name'

# Check the standalone inventory without fetching the runtime source.
declare_product runtime 10.0.0 linux-arm64
echo 'use_repo(dotnet, "dotnet_packages")' >> MODULE.bazel
bazel query @dotnet_packages//:all > "$TEST_TMPDIR/query.log"
assert_contains "$TEST_TMPDIR/query.log" "//:microsoft.netcore.app.ref__10.0.15"
declare_product runtime 10.0.0 osx-arm64
reject 'dotnet.source_runtime supports only'
declare_product runtime 10.0.0 linux-arm64 'dotnet.source_sdk(name = "dotnet_native", version = "11.0.100")'
reject 'Duplicate runtime repository name'

declare_product runtime 10.0.0 linux-arm64 'dotnet.source_sdk(name = "dotnet_bootstrap", version = "11.0.100")'
reject 'Duplicate runtime repository name'

# Explicit CoreCLR uses the runtime graph. The default above still uses the VMR.
declare_product runtime 11.0.0 linux-arm64 '' ', kind = "coreclr"'
echo 'use_repo(dotnet, "dotnet_packages")' >> MODULE.bazel
bazel query @dotnet_packages//:all > "$TEST_TMPDIR/query.log"
assert_contains "$TEST_TMPDIR/query.log" "//:microsoft.dotnet.xlifftasks__11.0.0-beta.26465.108"
declare_product runtime 11.0.0 linux-x64 '' ', kind = "coreclr"'
reject 'dotnet.source_runtime supports only'
declare_product runtime 11.0.0 linux-arm64 '' ', kind = "aspnetcore", system_bwrap = True'
reject 'system_bwrap applies only to standalone runtimes'

# Standalone ASP.NET Core shares the same native source, package inventory and bootstrap.
declare_product runtime 11.0.0 linux-arm64 '' ', kind = "aspnetcore-standalone"'
echo 'use_repo(dotnet, "dotnet_packages")' >> MODULE.bazel
bazel query @dotnet_packages//:all > "$TEST_TMPDIR/query.log"
assert_contains "$TEST_TMPDIR/query.log" "//:microsoft.dotnet.arcade.sdk__11.0.0-beta.26465.108"
declare_product runtime 10.0.0 linux-arm64 '' ', kind = "aspnetcore-standalone"'
reject 'Standalone ASP.NET Core requires 11.0.0'
declare_product runtime 11.0.0 linux-arm64 'dotnet.source_sdk(name = "dotnet_web", version = "11.0.100")' ', kind = "aspnetcore-standalone"'
reject 'Duplicate runtime repository name'

# Check early host rejection without fetching inputs or starting a producer.
(
    uname() { echo unsupported; }
    if (source "$scratch/msbuild-bazel/msbuild/source_sdk/preflight.sh") > "$TEST_TMPDIR/preflight.log" 2>&1; then
        echo "Unsupported source SDK host accepted" >&2
        exit 1
    fi
    assert_contains "$TEST_TMPDIR/preflight.log" "Use native Ubuntu 26.04 ARM64."
)

# Simulate the supported host and verify that startup options precede info.
(
    uname() { if [[ $1 == -s ]]; then echo Linux; else echo aarch64; fi; }
    source() { ID=ubuntu VERSION_ID=26.04; }
    id() { echo 1000; }
    gpg() { :; }
    gpgv() { :; }
    dpkg-deb() { :; }
    unshare() { :; }
    df() { [[ "$3" == "/work/base" ]] && echo 80G; }
    launcher() {
        [[ "$*" == '--batch --output_base=/work/base info output_base' ]] || return 1
        echo /work/base
    }
    RULES_MSBUILD_BAZEL=launcher
    RULES_MSBUILD_BAZELISK=missing
    . "$scratch/msbuild-bazel/msbuild/source_sdk/preflight.sh" --batch --output_base=/work/base
    unset RULES_MSBUILD_BAZEL
    RULES_MSBUILD_BAZELISK=launcher
    . "$scratch/msbuild-bazel/msbuild/source_sdk/preflight.sh" --batch --output_base=/work/base
)

# Exercise the real Bazel command and both driver scratch layouts with a
# local fixture. The action waits for the observer before it may finish.
(
    sdk="$scratch/msbuild-bazel/msbuild/source_sdk"
    mkdir "$scratch/observer"
    cd "$scratch/observer"
    echo 'module(name = "observer")' > MODULE.bazel
    cp "$sdk/build-native.sh" .
    cat > BUILD.bazel <<'BUILD'
genrule(
    name = "fixture",
    srcs = ["build-native.sh", "fixture.sh"],
    outs = ["ready"],
    cmd = "bash fixture.sh $(@D) && touch $@",
    tags = ["local", "no-cache"],
)
BUILD
    cat > fixture.sh <<'FIXTURE'
source ./build-native.sh
mkdir -p "$1/external/producer"
for stage in product.stages/runtime product.generated; do
    (
        dir="$1/external/producer/$stage/native-scratch/source"
        mkdir -p "$dir"
        cd "$dir"
        emit() {
            echo "  [19:11:00.21] Building runtime"
            for i in {1..100}; do
                if grep -Fq "[SDK producer/$stage]" "$OBSERVER_LOG"; then
                    echo "  [19:29:25.78] Building runtime...done"
                    return 0
                fi
                sleep 0.1
            done
            echo "Observer did not report $stage" >&2
            return 1
        }
        log_build emit
    )
done
FIXTURE
    log="$scratch/live.log"
    RULES_MSBUILD_BAZEL="$BIT_BAZEL_BINARY" bash "$sdk/progress.sh" \
        --nosystem_rc --nohome_rc --noworkspace_rc "--output_base=$scratch/bazel" \
        build //:fixture "--action_env=OBSERVER_LOG=$log" > "$log" 2>&1 || { cat "$log"; exit 1; }
    assert_contains "$log" '[SDK producer/product.stages/runtime]'
    assert_contains "$log" '[SDK producer/product.generated]'

    # Preserve the first diagnostic even when it falls outside the log tail.
    if (
        source ./build-native.sh
        log_build bash -c 'echo "[10:00:00.00] Building roslyn"; echo "App.csproj: error NU1101: missing"; printf "%s\n" {1..150}; exit 7'
    ) > failure.log 2>&1; then
        echo "VMR failure lost in log pipeline" >&2
        exit 1
    fi
    assert_contains failure.log "Building roslyn"
    assert_contains failure.log "App.csproj: error NU1101: missing"
)
