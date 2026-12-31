# Runtime preparation and measurement

Use `bash scripts/setup-source-runtime.sh OUTPUT` to build and run the [source runtime app](../../examples/source-runtime-app/README.md#provision-an-apple-guest-or-refresh-the-graph). Both setup scripts run from a Git checkout with Bash and Bazelisk. Bazel fetches the pinned .NET SDK unless supplied through `RULES_MSBUILD_DOTNET_ROOT`.

## Run the recovery demo on Apple silicon

Start Apple Container and allow 60 GiB of free disk space. The default image import needs Python 3 on the Mac. Use a new host output directory for setup and a fresh absolute path **inside the consumer** for each run.

```bash
container system start
bash scripts/setup-runtime-demo.sh "$HOME/runtime-demo"
bash "$HOME/runtime-demo/run.sh" /tmp/runtime-demo-1
bash "$HOME/runtime-demo/run.sh" /tmp/runtime-demo-2 --test-cache=no
```

Setup seeds a cache, stops the producer and prepares a separate consumer. The first run requires remote recovery of the build and all nine test results. The second executes the tests. Add `--body-edit` to measure a Pipelines edit after recovery.

Keep the setup directory, consumer and cache. Resume interrupted setup with `bash scripts/setup-runtime-demo.sh "$HOME/runtime-demo" --resume`. To remove the stopped producer, use `--archive-producer` in place of `--resume`. The controller verifies ownership and records hashes of the retained rules, inputs and seed before deleting the producer.

## Run individual stages

On the [Debian 13 ARM64 worker](../../docs/support.md#debian-13-arm64-worker-image), run the drivers from the repository root. The launcher preserves the caller's working directory. Give each preparation and report a fresh destination.

```bash
prep=(bash scripts/managed.sh tests/runtime/Preparation/Preparation.csproj)
measure=(bash scripts/managed.sh tests/runtime/Measurement/Measurement.csproj)
"${prep[@]}" self-test
"${measure[@]}" self-test
mkdir -p "$OUTPUT"
"${prep[@]}" contract "$OUTPUT/mappings.json" --platform linux-arm64 --prepared-restore --resolve-references
```

| Command | Inputs and purpose |
| --- | --- |
| `downloaded SOURCE OUTPUT --slice=runtime-product --architecture=arm64 --distdir=DIRECTORY` | Prepare the pinned runtime graph from its verified source archive. The package update populates the directory for offline framework selection. |
| `application WORKSPACE NATIVE` | Add the app and native declarations to a fresh copy of the managed workspace. |
| `native-inputs SOURCE OUTPUT arm64` | Check the pinned source archive and bootstrap SDK, then write `OUTPUT/inputs.json`. Pass `OUTPUT` as `NATIVE` to `application` for Bazel-managed native source preparation. |
| `native SOURCE OUTPUT --ninja --jobs=4` | Prepare CoreCLR under `OUTPUT/native`. Add `--product` for the complete runtime. Use `native-synthetic WORKSPACE REPORT` for edit and recovery controls in a prepared Bazel fixture. |
| `native component OUTPUT/native OUTPUT/NAME NAME --ninja --jobs=4` | Prepare `libraries` and `host` separately for the complete runtime. Pass `OUTPUT` as `NATIVE` to `application`. |
| `demo pack --workspace WORKSPACE --archive FILE` | Export a source-only checkpoint. Supply it to `bash scripts/setup-runtime-demo.sh OUTPUT` with `--prepared-inputs FILE --prepared-sha256 HASH`. |

The managed preparation driver writes native source archives, build scripts and worker declarations directly. [The native recipe](native_recipe.json) defines product order and the compiler environment. Portable tests check normalized archive bytes, edits and worker contracts. Complete Linux native product and recovery parity remains a separate qualification gate.

In the generated application workspace, `bazelisk test //:runtime_test` builds a managed verifier with the declared SDK. It checks runtime files against their producers, runs the app from the layout and the extracted package, and checks that an installation missing CoreCLR fails to launch. The test outputs include `runtime.json` and logs for each launch.

## Compare a prepared CI workload

Use the [graph qualification commands](../graph_build/upstream/README.md) to prepare a qualified Linux ARM64 workspace and raw MSBuild results. The measurement driver expects the app and eight reviewed suites. The independent consumer needs the matching producer seed, an input-only workspace, and the same HTTP cache. Stop the producer first.

```bash
"${measure[@]}" recovered "$WORKSPACE" "$REPORT" --phase=consumer \
  --seed-report="$SEED" --output-base="$FRESH_BASE" --cache-url="$CACHE" \
  --host-space-path="$HOST_BIND" --demo --test-cache=no
"${measure[@]}" raw "$WORKSPACE" "$RAW_RESULTS" "$ASSETS" "$RAW_REPORT" \
  --host-space-path="$HOST_BIND" --fresh-outputs
"${measure[@]}" compare "$RAW_REPORT/summary.json" "$REPORT/summary.json" --case=unchanged
```

Use `--phase=producer` without `--seed-report` or `--demo` to write a seed. The default test policy requires execution. Use `--test-cache=yes` on both workers and `--require-test-recovery` on the demo consumer to check recovery of all nine test results. For direct case and binary parity, use `verify WORKSPACE RAW_RESULTS REPORT`.
