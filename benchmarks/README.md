# Benchmark harnesses

Current methods remain separate from historical benchmark results:

| Entry point | Scope |
| --- | --- |
| [Managed driver](#managed-graph-benchmarks) | Runtime, Avalonia, synthetic graphs, edit controls and paired qualification |
| `sustained.py` | Repeated catalog-app edits, HTTP/tests and Publish on qualified Linux ARM64 |
| `measure.py`, `resources.py`, `snapshot.py` | Timing and failure records, resource sampling and owned input snapshots |

Run benchmarks on Linux. Record the revision, tool pins, inputs and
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
| `runtime WORKSPACE RESULTS --output-base BASE [--samples N]` | [Runtime benchmark](../tests/graph_build/upstream/README.md#graph-qualification). Use `runtime --help` for all options |
| `avalonia WORKSPACE RESULTS --output-base BASE` | Forward arguments to the Python SimpleTheme worker. Use `avalonia --help` for edit selection |
| `synthetic-fixture DIR [--projects N]` | Generate a package-free SDK 10.0.405 chain with `//:benchmark`. Defaults to eight projects |
| `synthetic-edits DIR` | Check cold, no-op, body, resource and API builds on a four-project chain with Bazel and raw MSBuild |
| `qualification DIR --baseline-runner DLL --candidate-runner DLL [--width N] [--depth N] [--samples N]` | Compare private ProjectSync builds on the same graph. Defaults to three alternating pairs, width and depth four |
| `synthetic [--generated] [--conservative]` | Paired body/API edits with Restore outside both timers |
| `lanes` | Check warm and clean MSBuild, fresh packages and separately reported Restore |
| `edits WORKSPACE CONTRACT EDITS DIR [--only NAME ...] [--samples N] [--raw-state warm\|clean] [--raw-restore] [--package-state retained\|fresh] [--runner DLL]` | Run reviewed edits, restore source bytes and compare outputs. Repeated edits require a `sampleAfter` template with `${sample}` |
| `publish DIR [--width N] [--kib N] [--rules CHECKOUT] [--split [--keep-copies]]` | Generate a publication fan-out |
| `partitions DIR [--shape 17\|73\|273\|1057\|irregular] [--plan whole\|auto\|manual\|paired] [--jobs N] [--kib N] [--restricted] [--compare PREVIOUS]` | Measure builds and edits, including layout hashes. Use `--profile FILE` with the automatic plan |
| `sdk DIR --source-workspace SEED` | [Measure a source SDK consumer](../tests/source_sdk/LINUX_ARM64_11.md#larger-end-to-end-test) or substitute `--archive FILE` for a pinned SDK. Options include `--managed-only` for archives, `--native-runfiles`, `--sandbox-inputs`, `--share-restore`, `--ordinary-restore`, `--compact-jvm` and repeated `--bazel-option=FLAG` |
| `locked DIR --archive SDK --feed LOCAL --inventory LOCK [--infer-references]` | Generate the Iced 1.17.0 fixture. Run `bazelisk run //:sync` inside it, then append `targets.bazel` to `BUILD.bazel` |
| `incremental DIR [--projects N] [--feed LOCAL] [--grouped --compare WHOLE_DIR] [--warm-noops N] [--flat-workspace] [--bazel-option=FLAG]` | Measure and check build-time Sync and Build for seed, no-op, read-only recovery, body edit and source membership edit |
| `recovery WORKSPACE DIR [--defaults]` | Compare [HTTP recovery](../docs/performance.md#bazel-only-recovery-after-project-cache-retirement) and edits on the width-eight locked fixture. Use inferred references for defaults |
| `verify-sdk DIR --sdk SDK [--copy]` | Measure the production tree digest and mutation controls |
| `verify-packages DIR --workspace ROOT --contract FILE --sdk SDK --prepared TREE [--samples N]` | Verify production payload digests and restore keys. Linux `--apply` supports repeated `--compare-runner DLL` and `--cold`. Only use `--cold` as root in a disposable guest because it drops system page caches |

### Synthetic controls

`synthetic-edits` runs Bazel first with an empty output base and no disk or
remote action cache. It then uses the same downloaded SDK for raw builds with
build servers disabled. Each engine must preserve the reference assembly until
the API edit and change the implementation on each edit. The Bazel no-op must
skip graph execution. Compare changes within each engine, since the roots differ.
Keep `results.json`, execution logs and `*.measurement.json` together.

For `qualification`, build both ProjectSync DLLs with the pinned SDK. Each run
starts a new process and must regenerate identical JSON and Starlark declarations
without writing `bin` or `obj` into the authored projects. Read per-run durations
from `results.json` and medians from stdout.

### Build-time graph controls

On 64-bit Linux, use the pinned SDK for the driver and set `RULES_MSBUILD_BAZELISK`
to the Bazelisk executable. The fixture registers the pinned downloaded SDK as a
Bazel toolchain. For the 73-project fixture, populate a local feed with the pinned
Iced package. The fixture validates the archive digest, generates native project
locks and uses the pinned inventory for the measured builds. The synthetic graph
defaults to exactly 1,000 projects and uses no NuGet packages.

By default, `incremental` places all project directories under `src/` in one
root Bazel package. This keeps the number of top-level source links stable as
the graph grows. To stress Bazel's [execroot preparation](../docs/performance.md#package-free-no-op-scaling),
pass `--flat-workspace` to both the whole and grouped commands. It puts one
directory per project at the workspace root.

Use the same layout for both runs of a pair. Source paths affect debug
information and assembly hashes. Each summary records `workspaceLayout` as
`nested` or `flat`. The driver treats older summaries without that field as
`flat` and rejects comparisons across layouts.

```sh
project=tests/graph_build/Benchmarks/Benchmarks.csproj
evidence="$PWD/.cache/incremental-controls"
mkdir -p "$evidence/feed"
curl -fL https://api.nuget.org/v3-flatcontainer/iced/1.17.0/iced.1.17.0.nupkg \
    -o "$evidence/feed/iced.1.17.0.nupkg"
bash scripts/managed.sh "$project" incremental "$evidence/locked73" \
    --projects 73 --feed "$evidence/feed"
bash scripts/managed.sh "$project" incremental "$evidence/synthetic1000"
bash scripts/managed.sh "$project" incremental "$evidence/locked73-grouped" \
    --projects 73 --feed "$evidence/feed" --grouped --compare "$evidence/locked73"
bash scripts/managed.sh "$project" incremental "$evidence/synthetic1000-grouped" \
    --grouped --compare "$evidence/synthetic1000"
```

Each run uses two Bazel jobs, single-node MSBuild, a fresh loopback HTTP cache
and two output bases. The driver retains commands, execution logs, Sync phase
records, Build reports, RSS samples and file manifests in `DIR`. Seed, no-op and
read-only recovery must match by output path, SHA-256 and Unix mode. The body
edit changes the application output. The source membership edit adds a C# file
after restoring the original body. Wall time includes batch Bazel startup and
analysis.

Both `incremental` and `sdk` require 64-bit Linux. For each batch command a
fresh helper records the kernel RSS high-water mark (`commandMaxRssBytes`
or `maxRssBytes`). Separately, `processTree` samples the command and its
visible descendants through `/proc` about every 100 ms. The peak sum counts
shared pages in each process and can miss short-lived workers. Compare
`bytesByRoleAtPeak` for simultaneous values. The entries in `peakBytesByRole`
can come from different samples. Neither field includes command lines.

Nonempty fan-out payloads require .NET SHAKE256 support. On filesystems
without fs-verity, `verify-packages` reports why the kernel immutability
control could not run.

Add `--warm-noops N` to measure repeated no-ops after the standard batch no-op.
The driver starts a persistent Bazel server in the seeded output base and runs
one untimed build, then takes `N` samples on that server before shutting it
down. Wall time includes the Bazelisk client and build request. The samples
omit RSS sampling. After each build, including warmup, the driver verifies
zero recorded spawns and compares staged output paths, SHA-256 and Unix modes.
`warm-noop.summary.json` retains the wall times in run order, their median and
the nearest-rank p95. Batch results remain in `noop.summary.json`.

Grouped runs reuse the same fan-out inputs and pins. They give the edited
`Leaf1` and the shared `Leaf0` their own groups, build each branch as a group,
and compose the Entry runtime layout from split outputs. The package-free
fixture retains its embedded resources and mappings, so scoped Sync uses
source contents. The locked fixture uses strict reference inference across all
groups. Both request separate portable Restore per group. The driver runs the staged app
and checks its layout against the Entry output directory from the corresponding
whole-graph case by path, SHA-256 and Unix mode. Compiler counts come from executed GraphBuild actions only. Each batch writes a
`.profile.gz` timeline. The summary lists the durations of Bazel Sync action
spans in `syncActionSeconds`. Use execution logs to distinguish cache hits
from executed actions. The timings can overlap.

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
