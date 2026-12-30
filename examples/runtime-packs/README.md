# Publish with source-built .NET 11 packs

Use the [Debian 13 ARM64 prerequisites](../source-runtime-app/README.md#linux-arm64-with-bazel). From the repository root run

```sh
cd examples/runtime-packs
bazel test //:verify --jobs=1 --nocache_test_results --test_output=all
```

The [module](MODULE.bazel) registers an opt-in compiler SDK. It uses the verified .NET 11.0.101 SDK to run the tools and replaces all `Microsoft.NETCore.App` packs with outputs from the [pinned runtime](../../msbuild/source_runtime/11.0.1/source.json). This builds the .NET runtime and its packs from source. The compiler, its own runtime and the ASP.NET Core reference pack still come from the download.

To run the same publish checks with a source-built compiler, use the [component SDK example](component/README.md).

The [project](App.csproj) checks all 176 compiler references and the apphost template against the expected pack directories. The [test](verify.sh) runs two published executables with clean environments. The framework-dependent app loads CoreLib from the declared standalone runtime. The self-contained app loads it from its own publish directory, with every runtime asset compared byte for byte to the runtime pack.

Build `//:framework` or `//:self_contained` for an individual publish directory. Use these unsigned Linux ARM64 developer packs for local testing. See [runtime selection](../../docs/api.md#standalone-coreclr-runtime).

This package-free example checks C# publishing for one target. The targeting pack includes eight C# analyzers and generates `PlatformManifest.txt` from the 176 public reference assemblies. It does not model package conflicts with private runtime or cross-platform native files. The apphost pack contains the apphost template only.
