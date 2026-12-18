# Publish with the component SDK and standalone packs

Use the [source SDK prerequisites](../../source-sdk-app/README.md#prerequisites) on Ubuntu 26.04 ARM64. From the repository root run

```sh
cd examples/runtime-packs/component
bazel test @runtime_packs_app//:verify --jobs=1 --nocache_test_results --test_output=all
```

This module runs the [same two publishes and checks](../README.md) as the downloaded compiler example. Its [toolchain](BUILD.bazel) takes the compiler, its own host, shared frameworks and ASP.NET reference pack from the component SDK. The standalone runtime supplies the application's .NET reference, runtime and apphost packs. The framework-dependent app runs on that runtime. The self-contained app runs from its publish directory.

The SDK requests an `ubuntu.26.04-arm64` apphost when building the graph runner. The toolchain stages the same standalone apphost template there and under `linux-arm64` for the published app.

The two producers still use their pinned bootstrap inputs. Building the compiler also builds the runtime dependencies required by the upstream SDK. These unsigned developer packs replace the application packs only.

To reuse a disk cache, pass the same absolute `--disk_cache` path to both examples. The [module](MODULE.bazel) retains the SDK producer name used by the [source SDK app](../../source-sdk-app/MODULE.bazel) and imports the standalone runtime declared by the [parent module](../MODULE.bazel).
