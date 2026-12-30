# Source SDK qualification

Use the [Debian ARM64 SDK 11 example](../../examples/source-sdk-app/README.md) for production and recovery. The [ARM64 archive fixture](LINUX_ARM64_11.md#run-the-bazel-producer) exercises SDK extraction, compression and consumer toolchains on the same worker. [SDK 10 x64](LINUX_X64.md) retains acquisition and historical results. The managed driver builds with the repository SDK 11 via Bazelisk. For offline runs set `RULES_MSBUILD_DOTNET_ROOT` to the pinned SDK 11 installation before starting. This driver SDK is independent of the SDK under test.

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

The `prepare FRESH_ACTION` command writes a Bazel workspace for SDK 11.0.101 and a record of its pins. The fixture uses the public source SDK producer and its optional archive. Bazel acquires and verifies the source, bootstrap SDK and packages. See [producer and recovery steps](LINUX_ARM64_11.md#run-the-bazel-producer) before running the scenarios.
