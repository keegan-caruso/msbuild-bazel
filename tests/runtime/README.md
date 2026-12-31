# Runtime preparation and measurement

For an app built against the source runtime, use `python3 scripts/setup-source-runtime.py OUTPUT`. Keep the owned output directory to resume or run the app. The Apple Container controller and its saved run command work without a host SDK. On Linux the setup stages use the pinned SDK in the [Debian 13 ARM64 worker](../../docs/support.md#debian-13-arm64-worker-image).

For individual stages on the matching Linux worker, run the drivers from the repository root. The launcher preserves the caller's working directory. Give each preparation and report a fresh destination.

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
| `demo pack --workspace WORKSPACE --archive FILE` | Export a source-only checkpoint for `scripts/setup-runtime-demo.py`. The controller owns producer and consumer provisioning. |

The managed preparation driver writes native source archives, build scripts and worker declarations directly. `native_recipe.json` shares product order and the compiler environment with the retained Python host path. Portable tests check normalized archive bytes, edits and worker contracts; complete Linux native product and recovery parity remains a separate qualification gate.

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
