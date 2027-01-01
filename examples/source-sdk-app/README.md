# Build the .NET 11 SDK from source

Builds .NET SDK **11.0.101** + Core/ASP.NET Core **11.0.1** from signed VMR source on the [Debian 13 worker](../../docs/support.md#debian-13-arm64-worker-images) (4 CPUs, 12 GiB RAM, ≥60 GiB disk, private disk-backed `/tmp`). Defaults to ARM64; switch RID to `linux-x64` and the matching platform in [MODULE.bazel](MODULE.bazel) for x64.

```sh
cd examples/source-sdk-app
bazelisk run @dotnet//:doctor
bazelisk run //:app
bazelisk test //:tests
bazelisk build //:publish @dotnet//:archive
```

Set `components = True` (and `split_fsharp = True`) in `MODULE.bazel` for split component builds, or run `bash ../../msbuild/source_sdk/progress.sh run //:app` for live VMR progress. To verify remote cache recovery from two fresh output bases (add `--arg components required` for component builds):

```sh
jq -en --slurpfile seed "$LOG/seed.json" --slurpfile recovery "$LOG/recovery.json" \
  -f ../../tests/source_sdk/verify-recovery.jq
```

See [Advanced workflows](../../docs/advanced.md#source-built-sdks-and-standalone-runtimes).
