# Build the .NET 11 VMR on Linux ARM64

See [qualification prerequisites](README.md) for the managed driver SDK and offline setup.

Targets SDK **11.0.101** with `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` **11.0.1** (VMR commit `d203efbcc95e6e682202de9bfe890a1bfd20a3f9`, build ID `20261119.4`). Use the build-produced source archive from the [upstream release](https://github.com/dotnet/dotnet/releases/tag/v11.0.101) (release signature covers its ownership metadata).

For current SDK builds use the [Debian 13 ARM64 example](../../examples/source-sdk-app/README.md) and [compare full and component builds](#compare-the-full-and-component-sdk-builds). The manual Ubuntu bootstrap and archive recipes below cover the earlier qualification workspace.

## Prepare the bootstrap on Linux ARM64

In an empty directory with Bash, `curl`, GnuPG, GNU `tar`, `sha256sum`, and network access (keep original downloads; bootstrap replaces its working copy of the raw package archive):

```bash
set -euo pipefail
release=https://github.com/dotnet/dotnet/releases/download/v11.0.101
feed=https://builds.dotnet.microsoft.com/dotnet
bootstrap=11.0.100
previous=11.0.100-rtm.26529.118
raw=Private.SourceBuilt.Artifacts.$previous.centos.10-x64.tar.gz
curl -fLsS "$feed/source-build/dotnet-source-11.0.101-servicing.26569.104.tar.gz" -o source.tar.gz
curl -fLsS "$release/dotnet-11.0.101.tar.gz.sig" -o source.sig
curl -fLsS https://dot.net/release-key-2023 | gpg --dearmor > release-key.gpg
gpgv --keyring "$PWD/release-key.gpg" source.sig source.tar.gz
curl -fLsS "$feed/Sdk/$bootstrap/dotnet-sdk-$bootstrap-linux-arm64.tar.gz" -o sdk-bootstrap.tar.gz
curl -fLsS "$feed/source-build/$raw" -o "$raw"
sha256sum -c <<HASHES
9c4b9e31a3246e914aa7a854771981abea6eeb7dd0f635c42fe42694e4a70149  source.tar.gz
699951697c76af6ba714fbbe9b45372d1f189d00f303a67ba2e90d53acf630b2  sdk-bootstrap.tar.gz
61aa98655e3c023899b08099c453072470b2f9692824296e898886fe06294da0  $raw
HASHES
mkdir vmr
tar -xzf source.tar.gz --strip-components=1 -C vmr
mkdir -p vmr/.dotnet vmr/prereqs/packages/archive vmr/artifacts/{prep-bootstrap,log}
tar -xzf sdk-bootstrap.tar.gz -C vmr/.dotnet
cp "$raw" vmr/prereqs/packages/archive/
tar -xzf "$raw" -C vmr/artifacts/prep-bootstrap PackageVersions.props
(
  cd vmr
  cp eng/bootstrap/buildBootstrapPreviouslySB.csproj src/sdk/NuGet.config artifacts/prep-bootstrap/
  export DOTNET_ROOT="$PWD/.dotnet" DOTNET_CLI_HOME="$PWD/artifacts/cli-home"
  "$DOTNET_ROOT/dotnet" restore artifacts/prep-bootstrap/buildBootstrapPreviouslySB.csproj \
    /bl:artifacts/log/prep-bootstrap.binlog \
    -p:ArchiveDir="$PWD/prereqs/packages/archive/" -p:PortableTargetRid=linux-arm64
)
sha256sum vmr/prereqs/packages/archive/Private.SourceBuilt.Artifacts.Bootstrap.tar.gz
```

Signature verifies with key `A30E1CAFB4BBD279FEC7E47CFDBF53C24DB4872E`. Bootstrap consumes the CentOS x64 package collection and replaces target-specific packages via Linux ARM64 restore. Record the generated archive digest with the binlog. The 11.0.100 bootstrap SDK runs bootstrap and source build; product tests use the resulting 11.0.101 SDK.

## Run the Bazel producer

In the Linux ARM64 guest, set `rules` to the absolute checkout path and `native` to the qualified Ubuntu 26.04 / LLVM 18.1.8 native archive (see the [historical overlay procedure](native_overlay/README.md)). Preparation verifies source digest, bootstrap host arch/version, portable package inventory, and native archive digest. Use a fresh workspace with room for extracted VMR and intermediates:

```bash
export USE_BAZEL_VERSION="$(cat "$rules/.bazelversion")"
work=$(mktemp -d)
bash "$rules/scripts/managed.sh" tests/source_sdk/Qualification/Qualification.csproj prepare \
  "$PWD/source.tar.gz" "$PWD/vmr" "$work/workspace" \
  --pin="$rules/msbuild/source_sdk/pin-linux-arm64-11.json" \
  --native-tools="$native" \
  --native-tools-sha256=1854d067717cba3afe85c01e166e2a2c7d95c4dafea89e172b69da8b536c874a
(
  cd "$work/workspace"
  bazelisk --batch --output_base="$work/base" \
    --ignore_all_rc_files test //:smoke --jobs=1 --lockfile_mode=update \
    --test_output=all --execution_log_json_file="$work/producer.execution.json"
)
```

`//:smoke` consumes the SDK as a Bazel toolchain, builds a `net11.0` executable, and verifies its runtime version. The smoke test uses `//:stripped_console_runtime`, built with the qualified Linux C++ toolchain’s ELF strip tool. The strip action reads the declared Core host and framework files directly from the compiler’s execution layout. Request `//:console_runtime` separately for native debugging with the original symbols. The controller SDK compiles the Bazel driver; the VMR uses its pinned 11.0.100 bootstrap SDK to build the product toolchain.

## Run an app with the runtime alone

Use the [source runtime example](../../examples/source-runtime-11/README.md) for a declared runtime-only projection, app and smoke test. Request `@dotnet//:runtime_package` to export it separately. The [earlier tarball comparison](https://github.com/keegan-caruso/msbuild-bazel/blob/a623f952/tests/source_sdk/LINUX_ARM64_11.md#run-an-app-with-the-runtime-alone) requires its recorded revision.

## Recover the SDK and exercise consumers

For cache recovery, add `--remote_cache="$cache" --remote_upload_local_results=true --remote_cache_async=false --remote_download_outputs=all` to the producer test (`cache` = shared HTTP cache). With original workspace and output symlinks available:

```bash
bash "$rules/scripts/managed.sh" tests/source_sdk/Qualification/Qualification.csproj recover \
  "$work/workspace" "$work/recovery" --cache="$cache" --seed-output-base="$work/base"
bash "$rules/scripts/managed.sh" tests/source_sdk/Qualification/Qualification.csproj scenarios "$work/scenarios" \
  --workspace="$work/recovery/workspace" --output-base="$work/recovery/base" \
  --batch --bazel-startup-option="--output_user_root=$work/recovery/user" \
  --require-source-reuse --bazel-option="--remote_cache=$cache" \
  --bazel-option=--remote_upload_local_results=false \
  --bazel-option=--remote_download_outputs=all
```

For a fresh consumer that only runs the app (producer stopped, actions cached), download only top-level outputs and force test execution (SDK archive and expanded layouts stay remote):

```bash
cd "$work/workspace"
bazelisk --batch --output_base="$work/smoke-base" \
  --output_user_root="$work/smoke-user" --ignore_all_rc_files test //:smoke \
  --lockfile_mode=error --disk_cache= --remote_cache="$cache" \
  --remote_upload_local_results=false --remote_download_outputs=toplevel \
  --nocache_test_results --test_output=all
```

Verify this mode with the qualification driver (seed workspace and output symlinks available):

```bash
bash "$rules/scripts/managed.sh" tests/source_sdk/Qualification/Qualification.csproj recover \
  "$work/workspace" "$work/smoke-recovery" --cache="$cache" --smoke-only --locked
```

`--locked` copies the producer’s `MODULE.bazel.lock` and requires Bazel to accept it. Omit this flag for older seeds created with lockfiles disabled.

`--smoke-only` checks the SDK digest in Bazel's execution log against the seed archive and verifies printed runtime version; use full recovery above to download and hash SDK bytes locally. Full recovery checks a fresh output base, exact SDK archive digest, and smoke execution after body/API edits; the `scenarios` command packs/consumes a NuGet package, renders Razor, publishes an app, and checks its runtime.

### C# compiler inputs and the full SDK

The default C# compiler toolchain (`produced_managed_registered`) omits the SDK’s `DotnetTools` and `FSharp` directories and the NativeAOT runtime and ILCompiler packs. The full toolchain preserves all four at their original paths. Select it for F#, bundled CLI tools, or NativeAOT Publish:

```bash
bazelisk build //:YOUR_NATIVE_AOT_GRAPH \
  --extra_toolchains=//:produced_registered
```

`YOUR_NATIVE_AOT_GRAPH` is an authored graph with `PublishAot=true` and declared native compiler inputs (not in the smoke fixture). Switching toolchains changes compiler inputs without rebuilding the SDK archive; extraction verifies the exact pinned pack inventory.

Pass `--managed-only` to the managed `prepare` command to skip writing those four payloads during extraction. The layout still checks their directory entries. The archive stays complete, and selecting `//:produced_registered` requests a separate full extraction. Workloads that routinely need both should keep the default shared layout.

### Larger end-to-end test

After preparation, use the same rules checkout and its pinned controller tools. The [application benchmark](../../docs/performance.md#sdk-as-a-build-input) adds 73 projects to a disposable workspace, links the declared producer inputs and registers the generated toolchains. Keep the prepared directory available throughout. The application build depends on `//:sdk` through `//:layout`. A fresh action cache can therefore trigger the entire offline source build. ProjectSync runs separately with the pinned local SDK.

```bash
cd "$rules"
RULES_MSBUILD_DOTNET_ROOT="$(bazelisk run //tests/suites:dotnet -- --print-sdk-root)"
export RULES_MSBUILD_DOTNET_ROOT
"$RULES_MSBUILD_DOTNET_ROOT/dotnet" build tools/ProjectSync -c Release
bash scripts/managed.sh tests/graph_build/Benchmarks/Benchmarks.csproj sdk "$work/large" \
  --source-workspace "$work/workspace" --plan auto
```

On Linux, each case records `processTree.peakSummedRssBytes`, the simultaneous breakdown in `bytesByRoleAtPeak`, and each role's independent maximum in `peakBytesByRole`. Start with the largest role at the concurrent peak. The seed can include SDK production. Use the archive control to isolate consumer memory. Shared pages can count more than once.

Use a fresh output directory per run. To exercise only the compiler and app with the retained, SHA-256-pinned VMR archive, replace `--source-workspace "$work/workspace"` with `--archive "$sdk_archive" --managed-only`. This skips source production. Keep local outputs materialized so the probe can execute the app.

### Smaller transfers

For a complete SDK handoff, pass `--sdk-zstd` during preparation. The generated workspace uses Bazel-managed Python 3.15 for compression and extraction. Fetch that toolchain before going offline. Run the following command in the generated workspace.

```bash
bazelisk build //:sdk_zstd //:sdk_zstd_provenance
```

Distribute `bazel-bin/sdk_zstd.tar.zst`. Its sibling `sdk_zstd.provenance.json` records SHA-256 for the original gzip archive, the tar stream, and the zstd archive. The experimental `//:layout_zstd` target extracts the archive locally. For new consumers, [register the source SDK directly](../../docs/api.md#migrating-archive-declarations).

## Compare the full and component SDK builds

Use the [source SDK example](../../examples/source-sdk-app/README.md#what-bazel-builds) on Debian 13 ARM64. In the example directory, run the following commands first with the default `dotnet.source_sdk` declaration and then with [`components = True, split_fsharp = True`](../../docs/api.md#cache-sdk-components-separately). Set `mode=full` for the first run and `mode=components` for the second. Use an absolute, writable `work` directory outside the checkout.

```bash
base="$work/$mode-base"
bazelisk --output_base="$base" build @dotnet//:archive
archive="$(bazelisk --output_base="$base" cquery @dotnet//:archive --output=files)"
cp "$archive" "$work/$mode.tar.gz"
```

Compare the file hashes, modes and links after both runs. Archive timestamps and directory entries are ignored. Inspect the JSON report for added, changed and removed files.

```bash
bash "$rules/scripts/managed.sh" tests/source_sdk/Qualification/Qualification.csproj compare \
  "$work/full.tar.gz" "$work/components.tar.gz" "$work/payloads.json"
```

The earlier per-repository experiment only ran with a fixture controller. Use the [pinned checkout and instructions](https://github.com/keegan-caruso/msbuild-bazel/blob/d72b3ecfd7e335b522e6abbb92aa91fe7cc92cd6/tests/source_sdk/LINUX_ARM64_11.md#experimental-component-producer) to reproduce it.
