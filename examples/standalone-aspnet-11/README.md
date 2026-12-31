# Web app on source-built ASP.NET Core 11

Builds standalone CoreCLR + ASP.NET Core **11.0.1** (`kind = "aspnetcore-standalone"`) and runs a Kestrel web app on it.

## Prerequisites

Same [Debian 13 ARM64 prerequisites](../source-runtime-app/README.md#prerequisites) plus loopback HTTP access.

## Run

```sh
cd examples/standalone-aspnet-11
bazel run //:app --jobs=1
bazel test //:smoke --jobs=1 --nocache_test_results --test_output=errors
bazel build @dotnet//:runtime_package --jobs=1
```

Covers framework-dependent managed apps (omits ASP.NET Core analyzers/generators and browser assets). See [Advanced workflows](../../docs/advanced.md#standalone-coreclr-and-aspnet-core-runtimes).
