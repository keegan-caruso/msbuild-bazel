# Benchmark harnesses

Run on Linux with fresh output directories. For Linux native runtime edit loops, see [tests/source_sdk/README.md](../tests/source_sdk/README.md). Historical measurements live at [`bf9f3fed`](https://github.com/keegan-caruso/msbuild-bazel/blob/bf9f3fed/docs/performance.md).

## Managed graph benchmarks

Build standalone tools or set `RULES_MSBUILD_GRAPHBUILD` / `RULES_MSBUILD_PROJECTSYNC`:

```sh
project=tests/graph_build/Benchmarks/Benchmarks.csproj
bash scripts/managed.sh "$project" self-test
bash scripts/managed.sh "$project" synthetic --projects 32 --samples 3
bash scripts/managed.sh "$project" lanes
```

| Subcommand | Purpose |
| --- | --- |
| `runtime` / `avalonia` / `locked` / `sdk` | Runtime, Avalonia, Iced 1.17.0 locked, and 73-project source SDK benchmarks |
| `synthetic` / `synthetic-fixture` / `synthetic-edits` / `lanes` | Synthetic Bazel vs raw MSBuild edits and warm/clean lanes |
| `incremental` / `partitions` / `publish` / `edits` | Whole vs grouped Sync/Build, partition plans, publish fan-out, and edit replay |
| `recovery` / `qualification` / `verify-sdk` / `verify-packages` | HTTP cache recovery, paired ProjectSync comparison, and digest/key controls |

Run `bash scripts/managed.sh "$project" <subcommand> --help` for options. Example 64-bit Linux whole vs grouped run:

```sh
evidence="$PWD/.cache/incremental-controls"
bash scripts/managed.sh "$project" incremental "$evidence/synthetic1000"
bash scripts/managed.sh "$project" incremental "$evidence/synthetic1000-grouped" \
  --grouped --compare "$evidence/synthetic1000" --warm-noops 5
```
