# Publish with component SDK and standalone packs

Runs the same framework-dependent and self-contained publish verification as [runtime-packs](../README.md), pairing the source-built component SDK compiler with standalone .NET 11 packs.

## Prerequisites

Same [Debian 13 ARM64 prerequisites](../../source-sdk-app/README.md#prerequisites).

## Run

```sh
cd examples/runtime-packs/component
bazel test @runtime_packs_app//:verify --jobs=1 --nocache_test_results --test_output=all
```

Pass the same absolute `--disk_cache` path to both examples to share cached runtime/pack actions.
