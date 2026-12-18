# Run an app with a source-built .NET 11 runtime

Use the [source SDK prerequisites](../source-sdk-app/README.md#prerequisites) on Ubuntu 26.04 ARM64. From a development checkout run

```sh
cd examples/source-runtime-11
bazel run //:app
bazel test //:smoke
```

Expect `Hello from source-built .NET 11.0.0`. [MODULE.bazel](MODULE.bazel) registers a downloaded 11.0.100 compiler. [BUILD.bazel](BUILD.bazel) selects `@dotnet//:runtime` only for execution. The app checks that CoreLib and ASP.NET Core's HttpContext loaded from the host's shared frameworks and there is no SDK directory beside the host.

To inspect the runtime separately, run `bazel build @dotnet//:runtime`. The output tree contains the host, Core and ASP.NET Core shared frameworks, and notices. The producer still builds the full signed-source .NET distribution before copying these files from its installer tree. To export just the runtime tree, build `@dotnet//:runtime_package` to produce `runtime.tar.gz`. For the standalone .NET 10 developer runtime, use [source-runtime-app](../source-runtime-app/README.md).
