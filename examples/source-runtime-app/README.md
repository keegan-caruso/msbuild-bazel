# App on a source-built .NET 10 runtime

Compiles a `net10.0` app with downloaded SDK **11.0.101** and runs on CoreCLR/libraries built from [dotnet/runtime 10.0.16](../../msbuild/source_runtime/10.0.16/source.json). Requires the [Debian 13 ARM64 worker](../../docs/support.md#debian-13-arm64-worker-images) (4 CPUs, 12 GiB RAM, ≥32 GiB disk).

```sh
cd examples/source-runtime-app
bazel run //:app --jobs=1 -- --verify-product
bazel test //:smoke @dotnet//:package_test --jobs=1 --nocache_test_results
bazel build @dotnet//:runtime_package --jobs=1
```

Optional Apple Container launcher (`--resume`, `--cache-url=URL`, `--bazel-cache-read-only` supported):

```sh
container system start
bash scripts/setup-source-runtime.sh "$HOME/source-runtime" --worker-memory-gib 12
bash "$HOME/source-runtime/run.sh" --describe-runtime --verify-product
bash scripts/setup-source-runtime.sh "$HOME/source-runtime" --test
```

See [Advanced workflows](../../docs/advanced.md#standalone-coreclr-and-aspnet-core-runtimes).
