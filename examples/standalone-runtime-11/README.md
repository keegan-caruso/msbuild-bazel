# App on standalone .NET 11 CoreCLR

Compiles a console app with downloaded SDK **11.0.101** and runs it on source-built [dotnet/runtime 11.0.1](../../msbuild/source_runtime/11.0.1/source.json) (`kind = "coreclr"`).

## Prerequisites

Same [Debian 13 ARM64 prerequisites](../source-runtime-app/README.md#prerequisites) (4 CPUs, 12 GiB RAM, ≥32 GiB disk).

## Run

```sh
cd examples/standalone-runtime-11
bazel run //:app --jobs=1
bazel test //:smoke @dotnet//:package_test --jobs=1 --nocache_test_results
bazel build @dotnet//:runtime_package --jobs=1
```

See [Advanced workflows](../../docs/advanced.md#standalone-coreclr-and-aspnet-core-runtimes) for configuration details.
