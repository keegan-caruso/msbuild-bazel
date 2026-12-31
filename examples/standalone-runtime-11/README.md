# App on standalone .NET 11 CoreCLR

Compiles a console app with downloaded SDK **11.0.101** and runs it on source-built [dotnet/runtime 11.0.1](../../msbuild/source_runtime/11.0.1/source.json) (`kind = "coreclr"`).

## Prerequisites

The example selects ARM64. For x64, change both RIDs to `linux-x64` and register the [matching execution platform](../../docs/advanced.md#source-built-sdks-and-standalone-runtimes) in [MODULE.bazel](MODULE.bazel).

Use the [Debian 13 worker image](../../docs/support.md#debian-13-worker-images) (4 CPUs, 12 GiB RAM, ≥32 GiB disk).

## Run

```sh
cd examples/standalone-runtime-11
bazel run //:app --jobs=1
bazel test //:smoke @dotnet//:package_test --jobs=1 --nocache_test_results
bazel build @dotnet//:runtime_package --jobs=1
```

See [Advanced workflows](../../docs/advanced.md#standalone-coreclr-and-aspnet-core-runtimes) for configuration details.
