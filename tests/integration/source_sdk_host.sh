#!/usr/bin/env bash
set -euo pipefail
scratch=$1
set --
assert_contains() { grep -Fq -- "$2" "$1" || { cat "$1" >&2; echo "Missing: $2" >&2; exit 1; }; }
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
