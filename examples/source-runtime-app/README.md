# App on a source-built .NET 10 runtime

Bazel downloads SDK 11.0.101 to compile a net10.0 app and builds the host, CoreCLR, CoreLib and libraries from [pinned dotnet/runtime 10.0.16 source](../../msbuild/source_runtime/10.0.16/source.json). The app runs on this unsigned IL runtime. It does not build a new SDK.

## Linux ARM64 with Bazel

Use Bazelisk and the [Debian 13 ARM64 developer image](../../CONTRIBUTING.md#linux-on-apple-silicon). Give the guest 4 CPUs, 12 GiB RAM, at least 32 GiB free disk and network access for downloads. On Apple silicon, set `RULES_MSBUILD_CONTAINER_MEMORY=12G` when starting the runner. Bazel runs the native actions in the Linux sandbox using the image’s Clang 22.1.8 toolchain.

From the rules checkout, run the following commands. Bazel generates the managed graph from the pinned sources, mappings and locks. No Python setup or host .NET installation is needed.

```sh
cd examples/source-runtime-app
bazel run //:app --jobs=1 -- --verify-product
bazel test //:smoke @dotnet//:package_test --jobs=1 --nocache_test_results
bazel build @dotnet//:runtime_package --jobs=1
```

The app loads all 172 framework assemblies and checks globalization, compression and Visual Basic. The package test compares archive contents, hashes and executable bits to the Bazel layout. Use `bazel cquery @dotnet//:runtime_package --output=files` to locate the archive. See [runtime selection](../../docs/api.md#standalone-coreclr-runtime) to use this in another module.

## Provision an Apple guest or refresh the graph

Start at the root of a Git checkout with Bash, Bazelisk and download access. The managed setup launcher uses Bazel to fetch SDK 11.0.101 unless `RULES_MSBUILD_DOTNET_ROOT` points to that SDK. Set `RULES_MSBUILD_BAZELISK` to the executable if Bazelisk is outside `PATH`.

On Apple silicon, install Apple Container and allow 32 GiB free disk space. The default [Debian 13 ARM64 image](../../docs/support.md#debian-13-arm64-worker-image) import uses Python 3 on the Mac. To use an existing image, pass `--image` with its immutable `@sha256:` reference.

```sh
container system start
bash scripts/setup-source-runtime.sh "$HOME/source-runtime" --worker-memory-gib 12
bash "$HOME/source-runtime/run.sh" --describe-runtime --verify-product
bash scripts/setup-source-runtime.sh "$HOME/source-runtime" --test
```

Setup creates a worker, updates and checks packages, runs graph sync and verifies the app and runtime archive. Choose 12 GiB for SDK 11. The 8 GiB default previously exhausted guest memory. Changing the budget requires a fresh directory.

Inside the same Debian worker image on Linux ARM64, omit `--worker-memory-gib`. The driver verifies the worker manifest before compiling. For historical Ubuntu x64 qualification, see [the pinned results](../../docs/support.md#complete-source-runtime-product).

Choose a new output path and keep it for later runs. Repeat the setup command to resume with matching inputs, or pass `--resume` to require an existing setup. On the Mac, `run.sh` keeps its own controller and .NET runtime in the setup directory. Keep the worker as well. On Linux, retain the rules checkout and SDK.

In the prepared Linux workspace, Bazel owns remaining builds/tests (use the recorded launcher and cache options):

```sh
bazel build //:runtime_package
bazel test //:app_test //:runtime_test
```

`runtime_test` verifies producer hashes, executable bits and archive extraction. It launches the source-built runtime with a clean environment and checks that the host lists no SDKs and loads the expected components. The test uses Bazel’s sandbox. The native actions prepare shared source archives and version headers before compiling with the worker’s Clang toolchain.

Pass `--cache-url=http://CACHE:8080` (reachable from worker) to reuse Bazel actions. On Apple silicon, set `RULES_MSBUILD_SHARED_CACHE_SOCKET` to an existing host UNIX relay socket with an HTTPS DNS `--cache-url` to route via the guest relay preserving TLS identity (frozen per setup). Pass `--bazel-cache-read-only` on initial setup to disable Bazel action uploads (retained on resume/run).

`//:runtime_package` exports the unsigned IL developer runtime as `runtime-linux-arm64.tar.gz` with source provenance and upstream licenses. See [support](../../docs/support.md) for qualification/limits, [quick start](../quickstart/README.md#source-built-sdk) for source-built **SDK** compilation, and [runtime selection](../../docs/api.md#build-and-artifacts) for reusable declarations.
