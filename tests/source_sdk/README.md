# Source SDK qualification

Use the [Debian ARM64 SDK 11 example](../../examples/source-sdk-app/README.md) for production and recovery. The [ARM64 SDK 11](LINUX_ARM64_11.md) and [x64 SDK 10](LINUX_X64.md) archive recipes use the earlier Ubuntu environment. The managed driver builds with the repository SDK 11 via Bazelisk. For offline runs set `RULES_MSBUILD_DOTNET_ROOT` to the pinned SDK 11 installation before starting. This driver SDK is independent of the SDK under test.

From the repository root, run the portable controls or qualify a prepared SDK workspace. Pass a new directory for reports. Use `--require-source-reuse` only after seeding the producer.

```bash
driver=(bash scripts/managed.sh tests/source_sdk/Qualification/Qualification.csproj)
"${driver[@]}" self-test
"${driver[@]}" scenarios "$work/consumers" --workspace="$work/workspace" --output-base="$work/base" --require-source-reuse
"${driver[@]}" recover "$work/workspace" "$work/recovery" --cache="$cache" --seed-output-base="$work/base"
```

The scenarios use the [fixture projects](scenarios/) with the SDK version and framework from the workspace. They pack and consume a NuGet package, rebuild after an edit, render Razor, inspect the archive, and verify the published app runs on the selected host and Core library. Recovery checks cache hits, the SDK archive digest and fresh test runs after both body and API edits. Pass `--profile` to collect staging spans and runfiles inventories.

Run the language checks against the full SDK or add `--split-fsharp` to each command for the four-stage component SDK. With `--cache-url`, each check requires hits for every SDK production stage. Omit the cache URL to allow a fresh build.

```bash
"${driver[@]}" fsharp "$work/fs" --cache-url="$cache"
"${driver[@]}" vb "$work/vb" --cache-url="$cache"
```

Use `inventory VMR REPORT [--architecture=x64]` to verify pinned SDK 10 definition hashes and record unevaluated repository references and conditions. Use `bootstrap DIRECTORY --acquire` or `--verify` for the [x64 acquisition](LINUX_X64.md), then `bootstrap VMR` to run the stock Restore target. Compare two gzip SDK archives with `compare FIRST SECOND REPORT` to check payload bytes, modes and links independently of archive metadata.

The `prepare SOURCE_ARCHIVE PREPARED_VMR FRESH_ACTION` command writes the source, bootstrap and native inputs, the offline Bazel workspace, and an acquisition report. Follow the platform recipe for required pins and flags. The managed driver calls the Python native environment helper for the compiler and distribution checks. It uses normalized GNU tar headers, so archive bytes and Bazel action keys can differ from the older Python preparation. Seed and recover using the same prepared workspace.

To generate the native toolchain workspace without building it, use `assemble FRESH_OUTPUT --architecture=arm64 --prepare-only` or `assemble FRESH_OUTPUT --architecture=x64 --sdk --prepare-only`. Full assembly requires Ubuntu 26.04, a host C compiler, Python, Bazelisk and a case-sensitive filesystem. Follow [the x64 recipe](LINUX_X64.md) for a sealed compile, link and execution probe on the matching architecture. The SDK option selects the supplemental x64 package catalog.
