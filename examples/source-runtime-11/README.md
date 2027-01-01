# App on a full source-built .NET 11 runtime

Compiles with downloaded SDK **11.0.101** and runs on `@dotnet//:runtime` built from the full .NET 11 VMR on the [Debian 13 ARM64 worker](../../docs/support.md#debian-13-arm64-worker-images). For standalone CoreCLR without a full VMR build, see [standalone-runtime-11](../standalone-runtime-11/README.md).

```sh
cd examples/source-runtime-11
bazel run //:app
bazel test //:smoke
bazel build @dotnet//:runtime_package
```
