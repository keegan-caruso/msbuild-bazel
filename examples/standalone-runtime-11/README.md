# App on standalone .NET 11 CoreCLR

Use this example for a console app that needs only Microsoft.NETCore.App. For ASP.NET Core, use the [standalone web app](../standalone-aspnet-11/README.md) or the [full distribution](../source-runtime-11/README.md).

Use the [Linux ARM64 prerequisites](../source-runtime-app/README.md#linux-arm64-with-bazel). From the rules checkout, run these commands.

```sh
cd examples/standalone-runtime-11
bazel run //:app --jobs=1
bazel test //:smoke @dotnet//:package_test --jobs=1 --nocache_test_results
bazel build @dotnet//:runtime_package --jobs=1
```

The [module](MODULE.bazel) registers downloaded SDK 11.0.100 for compilation and requests `kind = "coreclr"` explicitly. Bazel builds [dotnet/runtime 11.0.0](../../msbuild/source_runtime/11.0.0/source.json) using the pinned graph. No host SDK or Python setup is required.

The app checks that the runtime root contains no SDK and that CoreLib and every managed framework member load from that root. The package test verifies all 181 managed and 16 native binaries against the layout. The archive contains an unsigned IL developer runtime. See [runtime selection](../../docs/api.md#standalone-coreclr-runtime).
