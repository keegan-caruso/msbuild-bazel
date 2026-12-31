# App on a source-built .NET 10 runtime

Downloads SDK **11.0.101** to compile a `net10.0` app and builds CoreCLR, CoreLib, host, and libraries from pinned [dotnet/runtime 10.0.16](../../msbuild/source_runtime/10.0.16/source.json).

## Prerequisites

- [Debian 13 ARM64 developer image](../../CONTRIBUTING.md#linux-on-apple-silicon) (`linux-sandbox`, Clang 22.1.8)
- 4 CPUs, 12 GiB RAM (`RULES_MSBUILD_CONTAINER_MEMORY=12G` on Apple silicon), ≥32 GiB free disk

## Run

```sh
cd examples/source-runtime-app
bazel run //:app --jobs=1 -- --verify-product
bazel test //:smoke @dotnet//:package_test --jobs=1 --nocache_test_results
bazel build @dotnet//:runtime_package --jobs=1
```

## Optional Apple Container launcher

```sh
container system start
bash scripts/setup-source-runtime.sh "$HOME/source-runtime" --worker-memory-gib 12
bash "$HOME/source-runtime/run.sh" --describe-runtime --verify-product
bash scripts/setup-source-runtime.sh "$HOME/source-runtime" --test
```

Pass `--resume` to reuse an existing setup directory, or `--cache-url=http://CACHE:8080` (`--bazel-cache-read-only` for read-only) for remote cache reuse. See [Advanced workflows](../../docs/advanced.md#standalone-coreclr-and-aspnet-core-runtimes) and [Support](../../docs/support.md).
