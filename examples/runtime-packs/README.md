# Publish with source-built .NET 11 packs

Pairs the downloaded SDK **11.0.101** compiler with source-built `Microsoft.NETCore.App` targeting, runtime, and apphost packs from [dotnet/runtime 11.0.1](../../msbuild/source_runtime/11.0.1/source.json), verifying both framework-dependent and self-contained publishes.

## Prerequisites

Same [Debian 13 ARM64 prerequisites](../source-runtime-app/README.md#prerequisites).

## Run

```sh
cd examples/runtime-packs
bazel test //:verify --jobs=1 --nocache_test_results --test_output=all
bazel build //:framework //:self_contained --jobs=1
```

To pair the same standalone packs with a source-built component compiler, see [component/README.md](component/README.md). See [Advanced workflows](../../docs/advanced.md#source-built-sdks-and-standalone-runtimes).
