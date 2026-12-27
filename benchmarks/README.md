# Benchmark harnesses

Current methods remain separate from historical benchmark results:

| Entry point | Scope |
| --- | --- |
| `scenarios.py` | Runtime, Avalonia and synthetic workload adapters |
| `qualification.py` | Paired private compiler qualification against explicit runner paths |
| `synthetic.py`, `synthetic_edits.py` | SDK 10.0.400 graph fixture and raw/Bazel edit parity |
| `sustained.py` | Repeated catalog-app edits, HTTP/tests and Publish on qualified Linux ARM64 |
| `measure.py`, `resources.py`, `snapshot.py` | Timing and failure records, resource sampling and owned input snapshots |

Use each entry point's `--help` and record its revision, tool pins, inputs and
cache state. Current measured results and their limits are in
[performance](../docs/performance.md).

## Managed graph benchmarks

From the rules checkout, [build the standalone tools](../CONTRIBUTING.md#standalone-tools) and select the pinned SDK. The driver uses GraphBuild and ProjectSync from those builds, or the paths supplied by `RULES_MSBUILD_GRAPHBUILD` and `RULES_MSBUILD_PROJECTSYNC`.

```sh
project=tests/graph_build/Benchmarks/Benchmarks.csproj
bash scripts/managed.sh "$project" self-test
bash scripts/managed.sh "$project" synthetic --projects 32 --samples 3
bash scripts/managed.sh "$project" lanes
```

Use a fresh `DIR` and disposable workspaces. Keep the generated profiles and JSON with each run.

| Arguments after the project | Scope |
| --- | --- |
| `synthetic [--generated] [--conservative]` | Paired body/API edits with Restore outside both timers |
| `lanes` | Check warm and clean MSBuild, fresh packages and separately reported Restore |
| `edits WORKSPACE CONTRACT EDITS DIR [--only NAME ...] [--samples N] [--raw-state warm\|clean] [--raw-restore] [--package-state retained\|fresh] [--profile] [--runner DLL]` | Run reviewed edits, restore source bytes and compare outputs. Repeated edits require a `sampleAfter` template with `${sample}` |
| `publish DIR [--width N] [--kib N] [--rules CHECKOUT] [--split [--keep-copies]]` | Generate a publication fan-out |
| `partitions DIR [--shape 17\|73\|273\|1057\|irregular] [--plan whole\|auto\|manual\|paired] [--jobs N] [--kib N] [--restricted] [--compare PREVIOUS]` | Measure builds and edits, including layout hashes. Use `--profile FILE` with the automatic plan |
| `sdk DIR --source-workspace SEED` | [Measure a source SDK consumer](../tests/source_sdk/LINUX_ARM64_11.md#larger-end-to-end-test) or substitute `--archive FILE` for a pinned SDK. Options include `--managed-only` for archives, `--native-runfiles`, `--sandbox-inputs`, `--share-restore`, `--ordinary-restore`, `--compact-jvm` and repeated `--bazel-option=FLAG` |
| `locked DIR --archive SDK --feed LOCAL --inventory LOCK [--infer-references]` | Generate the Iced 1.17.0 fixture. Run `bazelisk run //:sync` inside it, then append `targets.bazel` to `BUILD.bazel` |
| `recovery WORKSPACE DIR [--defaults\|--stable]` | Compare [HTTP recovery](../docs/performance.md#bazel-only-recovery-after-project-cache-retirement) and edits on the width-eight locked fixture. Use inferred references for defaults and qualified Ubuntu ARM64 for stable paths |
| `verify-sdk DIR --sdk SDK [--copy]` | Measure the production tree digest and mutation controls |
| `verify-packages DIR --workspace ROOT --contract FILE --sdk SDK --prepared TREE [--samples N]` | Verify production payload digests and restore keys. Linux `--apply` supports repeated `--compare-runner DLL`, `--profile` and `--cold`. Only use `--cold` as root in a disposable guest because it drops system page caches |

## Archived external benchmark runner

The optional upstream `bazel-bench` driver (`run.py`, `compare.py`), setup script
and dependency pins are preserved in the [complete `3ddc13ed` checkout](https://github.com/keegan-caruso/msbuild-bazel/tree/3ddc13ed/benchmarks).
That driver expects the historical `GraphBuild/bin/Release/net10.0` output;
current adapters derive their framework from the selected SDK. Its external
Python environment is no longer maintained here. For old results, use the
[recorded revisions and methods](../docs/performance.md#historical-measurements),
including the historical `scripts/bazel-launcher.sh` where required.

CSV sample completeness and failure validation remain in `measure.summarize`
with their regression tests. Removing the external driver does not change
current measurement, resource or snapshot contracts.
