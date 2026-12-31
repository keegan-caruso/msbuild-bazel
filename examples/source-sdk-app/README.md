# Build the .NET SDK and run an app

This example builds SDK 11.0.101, Core and ASP.NET Core 11.0.1 from the signed .NET release source. It uses the same three projects as the [downloaded SDK quick start](../quickstart/README.md). Run it inside a checkout containing this example. The 0.1.0 release predates this feature.

## Prerequisites

Use the [Debian 13 ARM64 worker image](../../docs/support.md#debian-13-arm64-worker-image) with Clang 22.1.8, Bazelisk and Bazel’s `linux-sandbox`. Allow four CPUs, 12 GiB of RAM and at least 60 GiB of free disk space for downloads, extracted sources and intermediates. Keep Bazel’s private, disk-backed `/tmp` enabled for each action. A shared temporary directory can cause concurrent builds to collide. The first run needs network access for repository downloads. Bazel supplies the bootstrap SDK.

Run the [SDK doctor](../../docs/api.md#check-the-local-build-environment) inside the worker to check the manifest and disk space. From the repository root, run

```sh
cd examples/source-sdk-app
bazelisk run @dotnet//:doctor
bazelisk run //:app
bazelisk test //:tests
bazelisk build //:publish
```

For a custom output base, use `bazelisk --output_base=/work/base run @dotnet//:doctor -- --output_base=/work/base` and `bazelisk --output_base=/work/base run //:app`.

Expect `Hello from MSBuild and Bazel`. The [Publish target](BUILD.bazel) exports the app under `bazel-bin/publish.layout`. Edit `Library/Message.cs` and rerun the app. The app and tests check the exact greeting, so update their expectations if you change it. Bazel generates the [build-time contract](../../docs/api.md#build-time-contracts) from the declared sources and projects. Changing them updates the graph on the next build.

## What Bazel builds

[MODULE.bazel](MODULE.bazel) registers the SDK and runtime toolchains together. Bazel verifies the signed source and pinned bootstrap packages. A downloaded controller SDK builds ArtifactTools. The [worker script](../../msbuild/source_native/build.sh) checks the Debian manifest against the declared digest before running the offline VMR build with bootstrap SDK 11.0.100 and previously source-built packages. The resulting SDK compiles the app and supplies its runtime.

The default SDK build runs as one long action after signature verification and bootstrap preparation.

For live repository milestones, use this optional launcher from the same example directory. It passes the command through to Bazel and follows the local SDK actions while they run.

```sh
bash ../../msbuild/source_sdk/progress.sh run //:app
```

Use `build`, `run` or `test`. Put startup options such as `--output_base=/work/base` before the command. The launcher uses the same Bazel overrides as preflight. It checks once a second, so short steps can disappear before the next check. Cache hits have no live output. For build failures, look for the last repository event and first compiler or restore errors in Bazel’s action output. The worker script removes scratch logs on exit.

To try [separate runtime, compiler and SDK actions](../../docs/api.md#cache-sdk-components-separately), add `components = True,` inside `dotnet.source_sdk(...)` in [MODULE.bazel](MODULE.bazel) before starting. Use the same commands above. To get the sorted lists of completed repositories, run `bazelisk build @dotnet//:layout --output_groups=+profile`.

Keep the workspace and Bazel output base between edits. App edits leave the SDK inputs unchanged. The compiler and runtime consume the installer tree directly. Run `bazelisk build @dotnet//:archive` only to export a distribution tarball. This target restores the installer modes and relative links from a manifest recorded before Bazel normalizes outputs. See [SDK selection](../../docs/api.md#sdks) and [qualification](../../docs/support.md#net-11-vmr-on-linux-arm64).

## Reuse a trusted remote cache

Use the same checkout revision, Bazel version and Linux ARM64 environment on both machines. Set `CACHE` to the cache URL and `LOG` to an absolute path outside the checkout on each machine. Only trusted producers should have write access. Keep execution logs private because they can include environment and path information.

On the producer, populate the cache from a fresh output base and wait for uploads to finish.

```sh
bazelisk run //:app --remote_cache="${CACHE:?}" --disk_cache= \
  --remote_accept_cached=false --remote_cache_async=false --remote_timeout=600s \
  --remote_download_outputs=toplevel --execution_log_json_file="${LOG:?}/seed.json"
```

Stop the producer. On a second machine with a fresh output base, fetch dependencies and then require cache hits for remotely cacheable actions.

```sh
bazelisk fetch //:app
bazelisk run //:app --remote_cache="${CACHE:?}" --disk_cache= \
  --remote_upload_local_results=false --experimental_remote_require_cached \
  --remote_timeout=600s --remote_download_outputs=toplevel \
  --execution_log_json_file="${LOG:?}/recovery.json"
```

Both commands must print `Hello from MSBuild and Bazel`. Bring the two execution logs together and verify that the recovered SDK action reports the same output paths, SHA-256 digests and sizes as the local producer.

```sh
jq -en --slurpfile seed "$LOG/seed.json" --slurpfile recovery "$LOG/recovery.json" \
  -f ../../tests/source_sdk/verify-recovery.jq
```

For the component SDK use a fresh output base on each side. Add `--arg components required` to the jq invocation to check that the runtime and compiler stages were also recovered. This compares action keys, paths, sizes and content hashes, including each intermediate stage report. It rejects missing, duplicate, failed or locally executed stages. An ordinary warm build can skip stages entirely.

After verification, replace `--experimental_remote_require_cached` with ordinary read-only access (`--remote_upload_local_results=false`) when developers should build misses locally. A cache hit proves reuse of an action. Top-level downloads can leave intermediate blobs unmaterialized. To exercise every download, request `@dotnet//:layout --output_groups=+components` with `--remote_download_outputs=all` on a fresh consumer. Keep seed permissions limited to trusted producers.

Repository downloads still run. With top-level downloads Bazel can leave unused SDK outputs in the cache. The comparison uses action metadata. See the [earlier archive-based measurements](../../docs/performance.md#source-sdk-cache-recovery).
