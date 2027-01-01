# Publish with source-built .NET 11 packs

Pairs downloaded SDK **11.0.101** (or the component source compiler in `component/`) with source-built `Microsoft.NETCore.App` packs from [dotnet/runtime 11.0.1](../../msbuild/source_runtime/11.0.1/source.json), verifying framework-dependent and self-contained publishes on the [Debian 13 ARM64 worker](../../docs/support.md#debian-13-arm64-worker-images).

```sh
# Downloaded compiler + standalone packs:
cd examples/runtime-packs
bazel test //:verify --jobs=1 --nocache_test_results --test_output=all
bazel build //:framework //:self_contained --jobs=1

# Component source compiler + standalone packs (share --disk_cache to reuse packs):
cd component
bazel test @runtime_packs_app//:verify --jobs=1 --nocache_test_results --test_output=all
```

See [Advanced workflows](../../docs/advanced.md#source-built-sdks-and-standalone-runtimes).
