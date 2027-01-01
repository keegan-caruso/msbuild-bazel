# App on standalone .NET 11 CoreCLR

Compiles with downloaded SDK **11.0.101** and runs on source-built [dotnet/runtime 11.0.1](../../msbuild/source_runtime/11.0.1/source.json) (`kind = "coreclr"`) on the [Debian 13 worker](../../docs/support.md#debian-13-arm64-worker-images) (4 CPUs, 12 GiB RAM, ≥32 GiB disk; defaults to ARM64, switch RID/platform in [MODULE.bazel](MODULE.bazel) for x64).

```sh
cd examples/standalone-runtime-11
bazel run //:app --jobs=1
bazel test //:smoke @dotnet//:package_test --jobs=1 --nocache_test_results
bazel build @dotnet//:runtime_package --jobs=1
```

See [Advanced workflows](../../docs/advanced.md#standalone-coreclr-and-aspnet-core-runtimes).
