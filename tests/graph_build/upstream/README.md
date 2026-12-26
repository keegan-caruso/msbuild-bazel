# Source-runtime body-edit trial

`runtime_source_trials.py` qualifies five Pipelines body edits in an independently qualified Linux ARM64 source-runtime product. It needs a fresh input-only closure (`runtime_product_recovery.py`) and uses `runtime_recovered_tests.py` for reviewed edits and log inspection. Baseline is reported separately from the five cycles. Not an API/native rebuild benchmark, raw MSBuild comparison, or performance evidence until run.

Production rules and harness are separate inputs: freeze production revision `$QUALIFIED_REVISION` (complete product qualification must pass first), use the reviewed harness commit containing this file, and record its commit and SHA256. Never substitute an unreviewed checkout as the oracle. Prerequisites: qualified product workspace, SDK 11.0.100 graph, exact qualification mappings + verified SHA256, strict `runtime_test` JSON oracle, healthy shared AC/CAS with seeded Bazel actions, Ubuntu 26 ARM64 worker, and fresh workspace + empty output base on guest-local storage with sufficient disk/memory. Use read-only credentials. The harness disables Bazel uploads and verifies fresh graph execution for the edits.

Place frozen production rules at `$TRIAL_ROOT/rules` and harness checkout at `$HARNESS`. Set `RULES_MSBUILD_DOTNET_ROOT`, `RULES_MSBUILD_BAZELISK`, `BAZELISK_HOME` (guest tools/cache), and `RULES_MSBUILD_BAZEL_CACHE_URL` (do not rely on `setup.json` or ambient defaults):

```sh
git -C "$TRIAL_ROOT/rules" rev-parse HEAD
sha256sum "$HARNESS/tests/graph_build/upstream/runtime_source_trials.py"
python3 "$TRIAL_ROOT/rules/tests/graph_build/upstream/runtime_product_recovery.py" \
  close "$PRODUCT_WORKSPACE" "$TRIAL_ROOT/workspace"
export RULES_MSBUILD_BAZEL_CACHE_URL="$READ_ONLY_CACHE_URL"
python3 "$HARNESS/tests/graph_build/upstream/runtime_source_trials.py" \
  "$TRIAL_ROOT/rules" "$TRIAL_ROOT/workspace" "$TRIAL_ROOT/output-base" "$RESULTS" \
  --qualification-mappings "$VERIFIED_MAPPINGS" \
  --expected-mappings-sha256 "$VERIFIED_MAPPINGS_SHA256" \
  --oracle "$INDEPENDENT_RUNTIME_TEST_JSON" \
  --revision $QUALIFIED_REVISION
```

Verify `rev-parse HEAD` matches the frozen revision (`--revision` only records it) and verify the harness SHA256. `close` rewrites the rules override to `../rules`, so workspace and rules must be siblings (or validate the override). `$RESULTS` and output base must be fresh and outside the workspace. The harness reads test evidence from local Bazel outputs or undeclared-outputs ZIP, verifies edit inputs against the closure manifest, mapping digest, baseline binary hashes, forced tests, implementation/reference hashes, and stable worker IDs, and restores edited files (modes/timestamps) afterward. Keep summaries/logs out of Git; any failed assertion fails qualification.

## Historical project-cache experiments

Use the [pre-retirement checkout](https://github.com/keegan-caruso/msbuild-bazel/tree/a7c86358984de8c60915fca651fb8a525895a0f3) for project-store fault injection (`runtime_cache_faults.py`), producer/consumer snapshot recovery (`runtime_remote.py`), raw replay omissions, and qualification Restore exemptions (`benchmarks/runtime_qualification.py` and `benchmarks/qualification.py --cached-edits`). Run the scripts with `--help` at that revision and use its [performance instructions](https://github.com/keegan-caruso/msbuild-bazel/blob/a7c86358984de8c60915fca651fb8a525895a0f3/docs/performance.md).

For current checks use `runtime_complete_remote.py` for Bazel Restore and graph hits, `runtime_http_recovery.py` for HTTP action recovery, and `runtime_benchmark.py` for raw-versus-graph output parity. Forced rebuilds execute a fresh graph. The diagnostic compiler inventories distinguish incremental raw builds from full graph execution.

## Archived JIT qualification

The .NET 10 Add1/JIT producer, raw-reference probe, connected source edits and
checkout preparation experiments are preserved at pinned revision
[`3ddc13ed`](https://github.com/keegan-caruso/msbuild-bazel/tree/3ddc13ed/tests/graph_build/upstream).
Use that checkout for the [qualification scope and commands](https://github.com/keegan-caruso/msbuild-bazel/blob/3ddc13ed/docs/support.md#unchanged-jit-tests)
and [measurements](https://github.com/keegan-caruso/msbuild-bazel/blob/3ddc13ed/docs/performance.md).
Its scripts use the historical `scripts/bazel-launcher.sh`; run the whole pinned
checkout for these experiment harnesses. Current runtime producer qualification
remains scoped by the current support matrix.

`runtime_jit_public_consumer.py` remains for tested input-only closure validation;
its CLI requires a historical producer workspace. Its `preparation_sources` helper
is also used by current source-runtime product recovery. Current source preparation,
raw-versus-graph benchmarks, correctness controls and runtime demo remain here.
