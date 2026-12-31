# Source SDK 11.0.101 on Debian 13

Pin file: [msbuild/source_sdk/pin-linux-11.json](../../msbuild/source_sdk/pin-linux-11.json) (signed VMR `d203efbc`, bootstrap SDK 11.0.100, controller SDK 10.0.405). Use the [Debian 13 worker](../../docs/support.md#debian-13-worker-images) (4 CPUs, 12 GiB RAM, ≥60 GiB free disk).

## Run the Bazel producer

```bash
driver=(bash scripts/managed.sh tests/source_sdk/Qualification/Qualification.csproj)
"${driver[@]}" prepare "$work/workspace"
cd "$work/workspace"
bazelisk --output_base="$work/base" build //:sdk //:layout
```

- On a Debian 13 x64 worker, pass `--architecture=x64` to `prepare` to exercise the x64 producer and check its SDK pack inventory. The default is `arm64`.
- Pass `--sdk-zstd` to `prepare` to also build `//:sdk_zstd`, `//:sdk_zstd_provenance`, and `//:layout_zstd`.
- Pass `--managed-only` to skip writing Native AOT / ILCompiler / CrossGen2 payloads during extraction.
- For normal consumer usage, declare `dotnet.sdk(name = "dotnet", version = "11.0.101", source = True)` directly (see [Advanced workflows](../../docs/advanced.md#source-built-sdks-and-standalone-runtimes)).

## Compare full and component SDK builds

From `examples/source-sdk-app`, run with default `dotnet.sdk(source = True, ...)` (`mode=full`) and with `components = True, split_fsharp = True` (`mode=components`):

```bash
cd "$rules/examples/source-sdk-app"
bazelisk --batch --ignore_all_rc_files --output_base="$work/$mode-base" build @dotnet//:layout \
  --output_groups=+profile,+modes --jobs=1 --lockfile_mode=off --disk_cache= \
  --spawn_strategy=linux-sandbox --execution_log_json_file="$work/$mode.json"
```

## Larger end-to-end test

Runs the 73-project `sdk` benchmark against a prepared source SDK workspace:

```bash
cd "$rules"
export RULES_MSBUILD_DOTNET_ROOT="$(bazelisk run //tests/suites:dotnet -- --print-sdk-root)"
"$RULES_MSBUILD_DOTNET_ROOT/dotnet" build tools/ProjectSync -c Release
bash scripts/managed.sh tests/graph_build/Benchmarks/Benchmarks.csproj sdk "$work/large" \
  --source-workspace "$work/workspace" --plan auto
```

## Check SOS with LLDB 22

Inside the full `apple_container_dev` image, build SOS from the pinned VMR and verify LLDB loads the plugin and registers the `sos` command.

For historical bootstrap preparation and per-repository experiments, see [`e798193b`](https://github.com/keegan-caruso/msbuild-bazel/blob/e798193bf4c18fdbcac70492c1c6138f156bb8bf/tests/source_sdk/LINUX_ARM64_11.md) and [`d72b3ecf`](https://github.com/keegan-caruso/msbuild-bazel/blob/d72b3ecfd7e335b522e6abbb92aa91fe7cc92cd6/tests/source_sdk/LINUX_ARM64_11.md).
