# Publish with the component SDK and standalone packs

Use the [source SDK prerequisites](../../source-sdk-app/README.md#prerequisites) on Debian 13 ARM64. From the repository root run

```sh
cd examples/runtime-packs/component
bazel test @runtime_packs_app//:verify --jobs=1 --nocache_test_results --test_output=all
```

This module runs the [same two publishes and checks](../README.md) as the downloaded compiler example. Its [toolchain](BUILD.bazel) takes the compiler, its own host, shared frameworks and ASP.NET reference pack from the component SDK. The standalone runtime supplies the application's .NET reference, runtime and apphost packs. The framework-dependent app runs on that runtime. The self-contained app runs from its publish directory.

The toolchain reads `NETCoreSdkRuntimeIdentifier` from the SDK’s bundled versions file. It stages the standalone apphost under the SDK’s RID (for example, `debian.13-arm64`) for the graph runner and under `linux-arm64` for the published app.

The two producers still use their pinned bootstrap inputs. Building the compiler also builds the runtime dependencies required by the upstream SDK. These unsigned developer packs replace the application packs only.

To reuse a disk cache, pass the same absolute `--disk_cache` path to both examples. The [module](MODULE.bazel) retains the SDK producer name used by the [source SDK app](../../source-sdk-app/MODULE.bazel) and uses the standalone packs exported by the [parent example](../BUILD.bazel).
