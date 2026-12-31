# Web app on source-built ASP.NET Core 11

Builds standalone CoreCLR + ASP.NET Core **11.0.1** (`kind = "aspnetcore-standalone"`) and runs a Kestrel web app on it.

## Prerequisites

The example selects ARM64. For x64, add `platforms = ["linux-x64"]` to `dotnet.runtime` and register the [matching execution platform](../../docs/advanced.md#source-built-sdks-and-standalone-runtimes) in [MODULE.bazel](MODULE.bazel).

Use the [Debian 13 worker image](../../docs/support.md#debian-13-worker-images) plus loopback HTTP access.

## Run

```sh
cd examples/standalone-aspnet-11
bazel run //:app --jobs=1
bazel test //:smoke --jobs=1 --nocache_test_results --test_output=errors
bazel build @dotnet//:runtime_package --jobs=1
```

Covers framework-dependent managed apps (omits ASP.NET Core analyzers/generators and browser assets). See [Advanced workflows](../../docs/advanced.md#standalone-coreclr-and-aspnet-core-runtimes).
