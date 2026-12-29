# Build the .NET SDK and run an app

This example builds SDK 11.0.101, Core and ASP.NET Core 11.0.1 from the signed .NET release source. It uses the same three projects as the [downloaded SDK quick start](../quickstart/README.md). Run it inside a checkout containing this example. The 0.1.0 release predates this feature.

## Prerequisites

Use native Ubuntu 26.04 ARM64, Bazelisk, Bash, GNU core utilities and tar, GnuPG (`gpg` and `gpgv`), `dpkg-deb` and the [Linux .NET prerequisites](../../docs/support.md#downloaded-sdk-platforms). The machine must permit unprivileged user namespaces and nested proc mounts for the declared Bubblewrap executable. Use UID and GID 1000 or 0. The measured guest had 4 CPUs and 8 GiB RAM. We recommend 60 GiB of free space for downloads, extracted sources, compiler tools and build intermediates. The first run needs network access. No host .NET SDK, Python setup script or preassembled native archive is required.

From the repository root, enter the example. The optional [SDK doctor](../../docs/api.md#check-the-local-build-environment) uses `unshare` from util-linux to probe namespace and proc mount support and reports free space on the Bazel output filesystem. It starts Bazel without building the SDK. A successful probe cannot guarantee that the declared Bubblewrap binary will run under local security policies.

```sh
cd examples/source-sdk-app
bazel run @dotnet//:doctor  # optional
bazel run //:app
bazel test //:tests
bazel build //:publish
```

For a custom output base, use `bazel --output_base=/work/base run @dotnet//:doctor -- --output_base=/work/base` and `bazel --output_base=/work/base run //:app`.

Expect `Hello from MSBuild and Bazel`. The [Publish target](BUILD.bazel) exports the app under `bazel-bin/publish.layout`. Edit `Library/Message.cs` and rerun the app. The app and tests check the exact greeting, so update their expectations if you change it. Bazel generates the [build-time contract](../../docs/api.md#build-time-contracts) from the declared sources and projects. Changing them updates the graph on the next build.

## What Bazel builds

[MODULE.bazel](MODULE.bazel) registers the SDK and runtime toolchains together. Bazel verifies the signed source and pinned bootstrap packages, assembles a native compiler tree from Ubuntu packages and builds the SDK locally in a separate network namespace. A downloaded controller SDK builds the driver and archive tool. The upstream build uses an RC SDK and previously source-built packages. The resulting SDK compiles the app and supplies its runtime.

Watch Bazel progress for source and Ubuntu package downloads, signature verification, compiler packaging, the local SDK build and publication of the installer tree. The default SDK build runs as one action and may show the same message for about half an hour on a first run.

For live repository milestones, use this optional launcher from the same example directory. It passes the command through to Bazel and follows the local SDK actions while they run.

```sh
bash ../../msbuild/source_sdk/progress.sh run //:app
```

Use `build`, `run` or `test`. Put startup options such as `--output_base=/work/base` before the command. The launcher uses the same Bazel overrides as preflight. It checks once a second, so short steps can disappear before the next check. Cache hits have no live output. For build failures, look for the last repository event and first compiler or restore errors in Bazel’s action output. The driver removes scratch logs on exit.

To try [separate runtime, compiler and SDK actions](../../docs/api.md#cache-sdk-components-separately), add `components = True,` inside `dotnet.source_sdk(...)` in [MODULE.bazel](MODULE.bazel) before starting. Use the same commands above. To see repository timings, run `bazel build @dotnet//:layout --output_groups=+profile`.

Keep the workspace and Bazel output base between edits. App edits leave the SDK inputs unchanged. The compiler and runtime consume the installer tree directly. Run `bazel build @dotnet//:archive` only to export a distribution tarball. This target restores the installer modes and relative links from a manifest recorded before Bazel normalizes outputs. See [SDK selection](../../docs/api.md#sdks) and [qualification](../../docs/support.md#net-11-vmr-on-ubuntu-arm64).

## Reuse a trusted remote cache

Use the same checkout revision, Bazel version and Linux ARM64 environment on both machines. Set `CACHE` to the cache URL and `LOG` to an absolute path outside the checkout on each machine. Only trusted producers should have write access. Keep execution logs private because they can include environment and path information.

On the producer, populate the cache from a fresh output base and wait for uploads to finish.

```sh
bazel run //:app --remote_cache="${CACHE:?}" --disk_cache= \
  --remote_accept_cached=false --remote_cache_async=false --remote_timeout=600s \
  --remote_download_outputs=toplevel --execution_log_json_file="${LOG:?}/seed.json"
```

Stop the producer. On a second machine with a fresh output base, fetch dependencies and then require cache hits for remotely cacheable actions.

```sh
bazel fetch //:app
bazel run //:app --remote_cache="${CACHE:?}" --disk_cache= \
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

Repository downloads and local Debian package extraction still run. With top-level downloads Bazel can leave unused SDK outputs in the cache. The comparison uses action metadata. See the [earlier archive-based measurements](../../docs/performance.md#source-sdk-cache-recovery).
