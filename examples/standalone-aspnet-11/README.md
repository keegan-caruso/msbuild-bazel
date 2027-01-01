# Web app on source-built ASP.NET Core 11

Builds standalone CoreCLR + ASP.NET Core **11.0.1** (`kind = "aspnetcore-standalone"`) and runs a Kestrel web app on the [Debian 13 worker](../../docs/support.md#debian-13-arm64-worker-images) (loopback HTTP required; defaults to ARM64, switch RID/platform in [MODULE.bazel](MODULE.bazel) for x64). Omits ASP.NET Core analyzers/generators and browser assets.

```sh
cd examples/standalone-aspnet-11
bazel run //:app --jobs=1
bazel test //:smoke --jobs=1 --nocache_test_results --test_output=errors
bazel build @dotnet//:runtime_package --jobs=1
```

See [Advanced workflows](../../docs/advanced.md#standalone-coreclr-and-aspnet-core-runtimes).
