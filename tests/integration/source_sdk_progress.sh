#!/usr/bin/env bash
set -euo pipefail
scratch=$1
set --
assert_contains() { grep -Fq -- "$2" "$1" || { cat "$1" >&2; echo "Missing: $2" >&2; exit 1; }; }
# Exercise both driver scratch layouts under the default spawn strategy.
# The action waits for the observer before it may finish.
(
    sdk="$scratch/msbuild-bazel/msbuild/source_sdk"
    mkdir "$scratch/observer"
    cd "$scratch/observer"
    echo 'module(name = "observer")' > MODULE.bazel
    cp "$sdk/build-native.sh" .
    # MSBuild can omit the diagnostic code. Keep that error in the summary
    # even when the tail contains only the parent project's failure.
    (
        source ./build-native.sh
        fail_build() {
            echo 'XliffTasks.targets(99,5): error : Resource is out of date'
            for _ in {1..125}; do echo progress; done
            echo 'Directory.Build.targets(633,5): error MSB3073: Command failed'
            return 1
        }
        if (log_build fail_build) > tail.log 2> errors.log; then exit 1; fi
        assert_contains errors.log 'error : Resource is out of date'
        assert_contains errors.log 'error MSB3073: Command failed'
    )

    cat > BUILD.bazel <<'BUILD'
genrule(
    name = "fixture",
    srcs = ["build-native.sh", "fixture.sh"],
    outs = ["ready"],
    cmd = "bash fixture.sh $(@D) && touch $@",
    tags = ["no-cache"],
)
BUILD
    cat > fixture.sh <<'FIXTURE'
source ./build-native.sh
mkdir -p "$1/external/producer"
for stage in product.stages/runtime product.generated; do
    (
        dir="$1/external/producer/$stage/native-scratch/source"
        mkdir -p "$dir"
        export RULES_MSBUILD_SDK_PROGRESS="$PWD/$1/external/producer/$stage/repositories.log"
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
        "--output_base=$scratch/bazel" \
        build //:fixture "--action_env=OBSERVER_LOG=$log" > "$log" 2>&1 || { cat "$log"; exit 1; }
    assert_contains "$log" '[SDK producer/product.stages/runtime]'
    assert_contains "$log" '[SDK producer/product.generated]'
)
