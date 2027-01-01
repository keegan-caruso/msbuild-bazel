# Benchmark harnesses

Run benchmarks on Linux with fresh output directories. Historical measurements are preserved at [`bf9f3fed`](https://github.com/keegan-caruso/msbuild-bazel/blob/bf9f3fed/docs/performance.md).

For Linux runtime edits, see [Compare native edit loops](../tests/source_sdk/native-metrics.md).

## Managed graph benchmarks

Build standalone tools or pass `RULES_MSBUILD_GRAPHBUILD` / `RULES_MSBUILD_PROJECTSYNC`:

```sh
project=tests/graph_build/Benchmarks/Benchmarks.csproj
bash scripts/managed.sh "$project" self-test
bash scripts/managed.sh "$project" synthetic --projects 32 --samples 3
bash scripts/managed.sh "$project" lanes
```

| Subcommand | Purpose |
| --- | --- |
| `runtime WORKSPACE RESULTS --output-base BASE [--samples N]` | Runtime graph benchmark (`runtime --help` for options) |
| `avalonia WORKSPACE RESULTS --output-base BASE` | Avalonia edit benchmark |
| `synthetic-fixture DIR [--projects N]` / `synthetic-edits DIR` | Generate and compare Bazel vs raw MSBuild edits |
| `qualification DIR --baseline-runner DLL --candidate-runner DLL` | Paired ProjectSync comparison |
| `synthetic [--generated] [--conservative]` / `lanes` | Paired body/API edits and warm/clean MSBuild lanes |
| `edits WORKSPACE CONTRACT EDITS DIR [...]` | Reviewed edit replay and output parity |
| `publish DIR [--width N] [--kib N] [--split]` | Publication fan-out fixture |
| `partitions DIR [--shape ...] [--plan whole\|auto\|manual\|paired]` | Partitioned build and edit measurements |
| `sdk DIR --source-workspace SEED` | [Source SDK consumer benchmark](../tests/source_sdk/LINUX_ARM64_11.md#larger-end-to-end-test) |
| `locked DIR --archive SDK --feed LOCAL --inventory LOCK` | Iced 1.17.0 locked graph fixture |
| `incremental DIR [--projects N] [--feed LOCAL] [--grouped --compare WHOLE_DIR] [--warm-noops N] [--flat-workspace]` | Whole vs grouped build-time Sync/Build seed, no-op, recovery, and edit measurements |
| `recovery WORKSPACE DIR [--defaults]` | HTTP cache recovery and edits on width-8 locked fixture |
| `verify-sdk` / `verify-packages` | Tree digest, payload digest, and restore key controls |

### Incremental example (64-bit Linux)

```sh
project=tests/graph_build/Benchmarks/Benchmarks.csproj
evidence="$PWD/.cache/incremental-controls"
bash scripts/managed.sh "$project" incremental "$evidence/synthetic1000"
bash scripts/managed.sh "$project" incremental "$evidence/synthetic1000-grouped" \
  --grouped --compare "$evidence/synthetic1000" --warm-noops 5
```

## Archived external runner

The historical `bazel-bench` Python driver (`run.py`, `compare.py`) is preserved at [`3ddc13ed`](https://github.com/keegan-caruso/msbuild-bazel/tree/3ddc13ed/benchmarks).
