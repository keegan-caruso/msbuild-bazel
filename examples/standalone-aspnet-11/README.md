# Web app on source-built ASP.NET Core 11

Use the [Linux ARM64 prerequisites](../source-runtime-app/README.md#linux-arm64-with-bazel) and a host that permits loopback HTTP. From the rules checkout, run the example and its executable test.

```sh
cd examples/standalone-aspnet-11
bazel run //:app --jobs=1
bazel test //:smoke --jobs=1 --nocache_test_results --test_output=errors
```

The [module](MODULE.bazel) selects `kind = "aspnetcore-standalone"`. Bazel builds CoreCLR, its packs and the ASP.NET Core shared framework. SDK 11.0.100 supplies the bootstrap compiler. The app compiles against source-built .NET and ASP.NET Core reference packs. Register both toolchains shown in the module to share one runtime build between the compiler and app on this platform.

The app starts Kestrel on an ephemeral port, verifies the response and shuts down. It prints `Hello from source-built ASP.NET Core` on success. The smoke test also checks the two source receipts, loads all 132 web assemblies from the runtime-only layout and verifies that the Windows EventLog API throws on Linux.

To export the runtime layout separately, run `bazel build @dotnet//:runtime_package --jobs=1`. The app and test consume the directory directly.

This developer build covers framework-dependent managed apps. It omits the ASP.NET Core analyzer and generator bundle and browser assets. The [full distribution](../source-runtime-11/README.md) remains the default .NET 11 source runtime. See [runtime selection](../../docs/api.md#standalone-aspnet-core).
