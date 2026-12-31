# Source-runtime body-edit trial

The managed `source-trials` command qualifies five Pipelines body edits in an independently qualified Linux ARM64 source-runtime product. It needs a fresh input-only closure (`product-recovery close`) and uses the shared managed recovery controls for reviewed edits and log inspection. Baseline is reported separately from the five cycles. Not an API/native rebuild benchmark, raw MSBuild comparison, or performance evidence until run.

Production rules and harness are separate inputs: freeze production revision `$QUALIFIED_REVISION` (complete product qualification must pass first), use the reviewed harness commit containing this file, and record its commit and SHA256. Never substitute an unreviewed checkout as the oracle. Prerequisites: qualified product workspace, SDK 11.0.101 graph, exact qualification mappings + verified SHA256, strict `runtime_test` JSON oracle, healthy shared AC/CAS with seeded Bazel actions, Debian 13 ARM64 worker, and fresh workspace + empty output base on guest-local storage with sufficient disk/memory. Use read-only credentials. The harness disables Bazel uploads and verifies fresh graph execution for the edits.

Place frozen production rules at `$TRIAL_ROOT/rules` and harness checkout at `$HARNESS`. Set `RULES_MSBUILD_DOTNET_ROOT`, `RULES_MSBUILD_BAZELISK`, `BAZELISK_HOME` (guest tools/cache), and `RULES_MSBUILD_BAZEL_CACHE_URL` (do not rely on `setup.json` or ambient defaults):

```sh
git -C "$TRIAL_ROOT/rules" rev-parse HEAD
git -C "$HARNESS" rev-parse HEAD
project=tests/graph_build/upstream/Qualification/Qualification.csproj
(cd "$HARNESS" && sha256sum tests/graph_build/upstream/Qualification/*.cs "$project" \
  tests/runtime/Measurement/RecoveryTools.cs tests/runtime/Preparation/RuntimePins.cs tools/ProjectSync/StarlarkLiteral.cs)
bash "$HARNESS/scripts/managed.sh" "$project" product-recovery \
  close "$PRODUCT_WORKSPACE" "$TRIAL_ROOT/workspace"
export RULES_MSBUILD_BAZEL_CACHE_URL="$READ_ONLY_CACHE_URL"
bash "$HARNESS/scripts/managed.sh" "$project" source-trials \
  "$TRIAL_ROOT/rules" "$TRIAL_ROOT/workspace" "$TRIAL_ROOT/output-base" "$RESULTS" \
  --qualification-mappings "$VERIFIED_MAPPINGS" \
  --expected-mappings-sha256 "$VERIFIED_MAPPINGS_SHA256" \
  --oracle "$INDEPENDENT_RUNTIME_TEST_JSON" \
  --revision $QUALIFIED_REVISION
```

Verify `rev-parse HEAD` matches the frozen revision (`--revision` only records it) and verify the harness SHA256. `close` rewrites the rules override to `../rules`, so workspace and rules must be siblings (or validate the override). `$RESULTS` and output base must be fresh and outside the workspace. The harness reads test evidence from local Bazel outputs or undeclared-outputs ZIP, verifies edit inputs against the closure manifest, mapping digest, baseline binary hashes, forced tests, implementation/reference hashes, and stable worker IDs, and restores edited files (modes/timestamps) afterward. Keep summaries/logs out of Git; any failed assertion fails qualification.

## Graph qualification

Run these commands from the repository root on the qualified Linux ARM64 worker. Use fresh directories outside the workspace. The raw controls use the pinned SDK, the actual workspace paths and the clean environment from `runtime_raw.sh`.

```sh
project=tests/graph_build/upstream/Qualification/Qualification.csproj
bash scripts/managed.sh "$project" qualify "$WORKSPACE" "$RESULTS/qualify" --output-base "$BASE"
bash scripts/managed.sh "$project" full-source "$SOURCE_ARCHIVE" "$WORKSPACE" "$RESULTS/raw"
bash scripts/managed.sh "$project" benchmark "$WORKSPACE" "$RESULTS/paired" --output-base "$FRESH_BASE" --samples 3
```

The benchmark records the actual raw workspace and SDK paths. Reference inventories use logical paths for comparisons across workers. For a multi-root run interrupted after the body edits, use `--continue-api-from RESULTS` with a new results directory and the retained Bazel output base. The harness copies the prior raw workspace, forces offline Restore to refresh absolute paths, then checks the baseline before timing API edits. The Restore and baseline times are excluded from the edit medians.

Both `benchmark` and `complete-remote` skip `--trim-between-rows` with a warning when the worker lacks `/usr/sbin/fstrim`. The free-space check still applies when you specify `--host-space-path`.

The optional `prepare SOURCE_ARCHIVE PACKAGE_FEED OUTPUT` command stages an offline graph from the pinned source and explicit NuGet archives. Build `tools/ProjectSync` in Release first. Select entries with repeated `--entry` or use a reviewed `--slice` and optional repeated `--also-slice`. The `reference-bindings CONTRACT INVENTORY OUTPUT` command converts the pinned raw Build inventory into a file for review before passing it to `--reference-bindings`. Use `suite WORKSPACE VSTEST` on a prepared combined source host to declare the reviewed VSTest suites, repeating `--slice` for each selection.

For `complete-remote`, use `--phase producer --cache-url URL` on the producer, stop it, then pass `--phase consumer --cache-url URL --seed-evidence FILE` with its `seed.json` on an independent worker. The consumer needs a relocated workspace and its own fresh output base. Add `--edits` for the reviewed implementation, API and compiler failure controls.

## Historical project-cache experiments

Use the [pre-retirement checkout](https://github.com/keegan-caruso/msbuild-bazel/tree/a7c86358984de8c60915fca651fb8a525895a0f3) for project-store fault injection (`runtime_cache_faults.py`), producer/consumer snapshot recovery (`runtime_remote.py`), raw replay omissions, and qualification Restore exemptions (`benchmarks/runtime_qualification.py` and `benchmarks/qualification.py --cached-edits`). Run the scripts with `--help` at that revision and use its [performance instructions](https://github.com/keegan-caruso/msbuild-bazel/blob/a7c86358984de8c60915fca651fb8a525895a0f3/docs/performance.md).

For current checks use `complete-remote` for Bazel Restore and graph hits, `http-recovery` for same-guest Debian 13 ARM64 HTTP action recovery, and `benchmark` for raw-versus-graph output parity. The HTTP control uses Python for the bounded cache fixture and POSIX process-group termination on a miss. Forced rebuilds execute a fresh graph. The diagnostic compiler inventories distinguish incremental raw builds from full graph execution.

## Standalone runtime experiments

For the standalone cold scorecard, suite compatibility and edit controls, linker ownership, downloaded DLL smoke test, managed and native input mutations, preparation cache and synthetic test settings, use the [complete qualification checkout](https://github.com/keegan-caruso/msbuild-bazel/tree/d72b3ecfd7e335b522e6abbb92aa91fe7cc92cd6/tests/graph_build/upstream). Run the scripts with `--help` there. These experiments use the workspace layout and tool pins from that checkout.

For current paired cold builds, use the [managed driver](../../../benchmarks/README.md#managed-graph-benchmarks) command `runtime --cold-build` with a qualified workspace and the output paths listed by `--help`.

## Archived JIT qualification

The .NET 10 Add1/JIT producer, raw-reference probe, connected source edits and
checkout preparation experiments are preserved at pinned revision
[`3ddc13ed`](https://github.com/keegan-caruso/msbuild-bazel/tree/3ddc13ed/tests/graph_build/upstream).
Use that checkout for the [qualification scope and commands](https://github.com/keegan-caruso/msbuild-bazel/blob/3ddc13ed/docs/support.md#unchanged-jit-tests)
and [measurements](https://github.com/keegan-caruso/msbuild-bazel/blob/3ddc13ed/docs/performance.md).
Its scripts use the historical `scripts/bazel-launcher.sh`; run the whole pinned
checkout for these experiment harnesses. Current runtime producer qualification
remains scoped by the current support matrix.

Use the same pinned checkout for the JIT consumer and its handoff tests.
For current runtime products, use `product-recovery close` for build inputs
or `close-sync` with `--preparation-base` to query the authored inputs of `//:sync`.
