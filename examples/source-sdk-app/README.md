# Build the .NET 11 SDK from source

Builds .NET SDK **11.0.101** + Core/ASP.NET Core **11.0.1** from signed VMR source and builds/runs the quickstart app on it.

## Prerequisites

- [Debian 13 ARM64 worker image](../../docs/support.md#debian-13-arm64-worker-images) (`linux-sandbox`, Clang 22.1.8, Bazelisk)
- 4 CPUs, 12 GiB RAM, ≥60 GiB free disk, and private disk-backed `/tmp` per action

## Run

```sh
cd examples/source-sdk-app
bazelisk run @dotnet//:doctor
bazelisk run //:app
bazelisk test //:tests
bazelisk build //:publish
```

Optional helpers:
- Live VMR progress: `bash ../../msbuild/source_sdk/progress.sh run //:app`
- Split component build: set `components = True` (and optional `split_fsharp = True`) on `dotnet.sdk(...)` in [MODULE.bazel](MODULE.bazel).
- Export tarball: `bazelisk build @dotnet//:archive`

## Remote cache verification

Seed from a fresh output base, then recover on a second fresh output base with `--remote_upload_local_results=false --experimental_remote_require_cached` and compare execution logs:

```sh
jq -en --slurpfile seed "$LOG/seed.json" --slurpfile recovery "$LOG/recovery.json" \
  -f ../../tests/source_sdk/verify-recovery.jq
```

Add `--arg components required` for component builds. See [Advanced workflows](../../docs/advanced.md#source-built-sdks-and-standalone-runtimes).
