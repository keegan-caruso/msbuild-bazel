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
