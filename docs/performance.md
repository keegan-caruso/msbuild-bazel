# Performance versus raw MSBuild

The [servicing update](#warm-builds-after-the-net-11-servicing-update) and [rule analysis](#deferred-grouped-selection-and-shared-sdk-classification) comparisons cover Bazel **9.4.0** and .NET SDK **11.0.101**. Earlier graph measurements use Bazel **9.3.3** and .NET SDK **11.0.100** with Bazel-only action caching (no project cache or platform workers). Full pre-retirement benchmark logs are preserved at pinned revisions [`890ad4d6`](https://github.com/keegan-caruso/msbuild-bazel/blob/890ad4d6/docs/performance.md) and [`a7c86358`](https://github.com/keegan-caruso/msbuild-bazel/blob/a7c86358984de8c60915fca651fb8a525895a0f3/docs/performance.md).

## WPF source edits on Windows x64

A noninteractive Windows Server 2025 x64 run of the [WPF edit fixture](../tests/graph_build/upstream/wpf/inventory.md#measure-wpf-edits)
used Bazel 9.3.3, two jobs, SDK 11.0.100-rc.1.26425.128 and a new disk cache.
After preparing the producer, the standalone consumer's first Sync built
the 91-project source graph and packs in 1,181.136 s (16 spawns). The app
built in 22.207 s (one spawn). Neither command had a disk hit. The app,
its disposable copy and the missing-DLL control passed.

The edit fixture added one observation of the button automation peer,
then used that app as its baseline. Times are command wall seconds. Launch
includes `bazel run //:app` (recorded before `bazel info bazel-bin` passed
`--action_env`, so each Launch also re-analyzed the graph). Sync is the
consumer's `//:sync -- --check`. Spawns and disk hits count build execution
records only.

| Phase | Build | Launch | Sync | Spawns / hits | Graphs executed |
| --- | ---: | ---: | ---: | ---: | --- |
| Baseline | 58.932 | 10.466 | 18.433 | 1 / 0 | App |
| Warm | 1.736 | 7.437 | 17.365 | 0 / 0 | None |
| XAML | 19.627 | 9.301 | 15.825 | 1 / 0 | App |
| Revert XAML | 7.248 | 9.544 | 16.542 | 1 / 1 | None |
| Shared C# | 19.687 | 9.419 | 17.247 | 1 / 0 | App |
| Revert shared C# | 6.901 | 9.310 | 17.116 | 1 / 1 | None |
| Framework | 993.559 | 9.486 | 15.993 | 3 / 0 | Framework and app |
| Revert framework | 14.004 | 9.638 | 18.494 | 3 / 3 | None |
| Fresh output base | 62.892 | 15.697 | 18.580 | 15 / 15 | None |

The XAML edit changed BAML, the app DLL and the rendered pixel from
`A06020FF` to `802040FF`. The shared C# edit changed the library and
the message after two clicks to `desktop-v2:2`. The framework edit
changed PresentationFramework and the peer class name to `EditedButton`.
Every revert and recovery restored all four baseline hashes and behavior.
Producer Sync checks passed before the edit series (336.228 s), during
the framework edit (314.048 s) and after recovery (282.692 s). Recovery
used the same host, checkout and disk cache. This run did not exercise
remote or cross-host reuse.

## WinForms source edits on Windows x64

One noninteractive Windows x64 run of [the edit fixture](../tests/graph_build/upstream/winforms-direct.md#measure-independent-edits-on-windows-x64)
used Bazel 9.3.3, two jobs, SDK 11.0.100-rc.1.26425.128 and a fresh disk cache.
After Init, the direct consumer's first Sync built the upstream framework in
608.770 s (14 spawns). The app and both packs built in 15.261 s (3 spawns).
Neither command had a disk hit.

A second consumer added a form resource and shared library, reusing the
framework after Sync. Times below are command wall seconds. Spawns and disk
hits count build execution records only. Launch includes `bazel run //:app`.
Sync checks used `//:sync -- --check`.

| Phase | Build | Launch | Sync check | Spawns / hits | Graphs executed |
| --- | ---: | ---: | ---: | ---: | --- |
| First build | 12.957 | 8.659 | 2.087 | 2 / 1 | App |
| Warm | 0.861 | 3.079 | 1.701 | 0 / 0 | None |
| Resource | 10.027 | 3.555 | 1.767 | 1 / 0 | App |
| Revert resource | 2.774 | 3.470 | 1.721 | 1 / 1 | None |
| Shared C# | 9.891 | 3.592 | 1.952 | 1 / 0 | App |
| Revert shared C# | 2.760 | 3.622 | 1.780 | 1 / 1 | None |
| Framework | 426.751 | 3.821 | 1.658 | 7 / 0 | Framework and app |
| Revert framework | 3.799 | 3.670 | 2.506 | 7 / 7 | None |
| Fresh output base | 26.561 | 9.178 | 3.938 | 13 / 13 | None |

The resource changed the form title, the shared library changed the message
after two clicks and the framework changed the button's string representation.
Producer Sync also passed during the framework edit. Each revert and the
fresh output base restored baseline behavior and all three DLL hashes.
Recovery used the same host, checkout and disk cache. Cross-host and remote
cache recovery remain unverified for this fixture.

## WPF upstream test runs

One [Windows x64 comparison](../tests/graph_build/upstream/wpf/suites.md#noninteractive-windows-results)
at `d35333eb` (PR #462) used Bazel 9.3.3, SDK `11.0.100-rc.1.26425.128` and
the runtime pack from producer `401be2b3`. Each suite ran upstream first in
noninteractive Session 0. Seconds include process startup, the managed load
probe and test execution, excluding the build, directory copies and post-run
verification. These are single observations; strict qualification failed on
the two matching `PresentationCore` ContextColor tests.

| Suite | Upstream products (s) | Graph products (s) | Result on each side | Exit code on each side |
| --- | ---: | ---: | --- | ---: |
| System.Xaml | 3.268 | 2.519 | 2,394 passed | 0 |
| WindowsBase | 6.112 | 6.210 | 21,014 passed, 2 skipped | 0 |
| PresentationCore | 3.249 | 3.081 | 947 passed, 2 failed, 29 skipped | 2 |

## WinForms upstream test runs

One [Windows x64 comparison](../tests/graph_build/upstream/winforms-suites.md#noninteractive-windows-results)
from PR #455 (`6e772ad4`, measured on pre-integration commit `6a5889d7`) used
Bazel 9.3.3, two jobs and SDK 11.0.100-rc.1.26425.128.
After Init the six-entry pack build took 505.309 s (26 internal actions,
14 local). The separate upstream solution filter built the test projects
and their dependencies in 86.97 s using an already populated package cache.
The builds cover different outputs.

| Suite | Upstream products (s) | Graph products (s) | Result on each side |
| --- | ---: | ---: | --- |
| Primitives | 5.568 | 5.613 | 1,320 passed, 22 skipped, 3 failed |
| Private.Windows.Core | 2.934 | 2.956 | 872 passed |

Times cover process startup and execution with the load probe. Each suite
ran upstream first. These are single observations in noninteractive Session 0.

## Source-built SDK and runtime packs

For Debian 13 ARM64 with LLVM 22.1.8, see the [SDK](support.md#net-11-vmr-on-linux-arm64) and [native runtime](support.md#standalone-coreclr-with-bazel) reproducibility and read-only cache checks. These checks do not measure the speed impact of changing compilers.

The following historical runs used Ubuntu 26.04 ARM64 guests (4 CPUs, 11–12 GiB RAM), Bazel 9.3.3, SDK 11.0.100 and VMR `297acf93`. Each used a different host or cache state. The [Debian worker](support.md#debian-13-arm64-worker-image) supplies native tools in the image, so current builds omit the per-workspace package extraction shown here.

### Direct source SDK build

[examples/source-sdk-app](../examples/source-sdk-app/README.md) (`--jobs=2`, caches disabled, Mac mini ARM64 guest):

| Step | Seconds | Spawns / notes |
| --- | ---: | --- |
| `build @dotnet//:layout` | 1,796.2 | One `SourceSdkBuild` (1,630.9 s; 1,575.8 s upstream); peak guest disk observed 28.63 GiB |
| `run //:app` (SDK warm) / repeat | 11.7 / 0.37 | 4 actions / 0 spawns |
| Library body edit + `run //:app` | 2.47 | `MSBuildGraph` + `MSBuildGraphRuntime` only |
| Forced `test //:tests` (before / after edit) | 0.29 / 0.24 | Passed |
| `run //:sync -- --check` / `build @dotnet//:archive` | 3.14 / 30.48 | Sync check / optional `SourceSdkArchive` only |

#### Independent SDK recovery

Same-guest loopback HTTP cache (16 GiB limit, producer stopped before read-only consumer with fresh checkout/base): `run //:app` dropped from **1,734.4 s** (seed with uploads) to **15.4 s** (10 remote hits, 1 local `dpkg-deb` unpack; 375 GETs, 0 PUTs; all 6,623 SDK outputs verified by `verify-recovery.jq`).

### Component SDK build

`dotnet.source_sdk(..., components = True)` on MacBook Pro Ubuntu ARM64 guest (`--jobs=2`, local disk cache):

| Action | Seconds | Scope |
| --- | ---: | --- |
| `SourceSdkComponentRuntime` | 1,347.9 | Source-build assets, Arcade, Cecil, command-line-api, runtime |
| `SourceSdkComponentCompiler` | 591.4 | 14 repos (Roslyn, MSBuild, NuGet, ASP.NET Core, F#) |
| `SourceSdkAssemble` | 330.0 | SDK assembly & VMR finish checks |

Total local action time: **37m 49s** (includes repeated source extraction per isolated stage). With the SDK warm: first `run //:app` **7.52 s**, repeat **0.17 s** (0 spawns), library edit **2.93 s**. Copying the three stages' disk-cache entries to a Mac mini recovered runtime/compiler/layout in **1.36 / 0.79 / 2.48 s** and ran the [component runtime-packs](../examples/runtime-packs/component/README.md) `verify` suite on a fresh base in **32.35 s** (32 disk hits).

#### Independent F# compilation and HTTP recovery

With `components = True, split_fsharp = True` on Mac mini Ubuntu ARM64 (18 GiB loopback HTTP cache): Runtime **1,129.1 s** (341 outputs), Compiler-without-F# **465.7 s** (156 outputs), F# **396.1 s** (3 outputs), SDK assembly **264.7 s** (6,624 outputs). After stopping the producer, a fresh read-only consumer recovered with `--remote_download_outputs=all` in **44.0 s** (13 remote hits, 1 local `dpkg-deb`, 12,177 GETs, 0 PUTs; all 6,623 layout files matched).

### Standalone runtime pack recovery

[examples/runtime-packs](../examples/runtime-packs/README.md) on MacBook Ubuntu ARM64 (`--jobs=1`, 6 GiB loopback HTTP cache): cold seed **1,461.7 s** (3.22 GB cached); read-only fresh-base recovery **45.5 s** (24 remote hits, 1 local `dpkg-deb`); forced `test //:verify` **2.32 s**; repeat **0.45 s** (0 spawns); `Program.cs` edit + forced test **5.18 s**. Cross-machine recovery remains open.

### Source SDK cache recovery

Earlier cross-host archive-based recovery (MacBook Pro producer → Mac mini read-only consumer over 50 GiB HTTPS cache, rules `770e5087`): producer **2,659.1 s** (`SourceSdkBuild` 1,736.9 s), consumer fetch **77.3 s** + run **11.2 s** (or **80.7 s** cold fetch+run; 11 remote hits, 1 local `dpkg-deb`, matching 411 MB archive SHA-256).

## Standalone runtime managed graphs

One sequential sample per runtime and revision on the same Ubuntu 26.04 ARM64 guest (4 CPUs, 12 GiB) used Bazelisk 1.29.0, Bazel 9.3.3, SDK 11.0.100 and two Bazel jobs. The full-archive baseline (`80559c47`) and projected candidate (`77637b46`) used the same runtime source pins. The table gives command wall seconds.

| Phase | .NET 10.0.0, full / projected | .NET 11.0.0, full / projected |
| --- | ---: | ---: |
| Cold Sync | 1,177.13 / 1,232.40 | 1,216.96 / 1,238.55 |
| Prepared Restore | 46.46 / 47.18 | 47.58 / 44.44 |
| Managed Build | 1,083.94 / 1,111.92 | 1,206.76 / 1,120.40 |
| Build no-op | 0.60 / 0.65 | 1.08 / 0.67 |

Cold Sync took 4.7% longer for .NET 10 and 1.8% longer for .NET 11, missing the 50% reduction target. The new projection action took 64.1 and 68.1 s. The qualification action took 1,162.0 / 1,155.7 s for .NET 10 and 1,200.6 / 1,159.1 s for .NET 11 (full / projected). Private MSBuild Build accounted for about 1,100 s of projected Sync and invoked the compiler 693 and 812 times respectively, the same counts as the full-archive control.

Both revisions reused prefetched downloads. The baseline disabled action caches and restarted Bazel between Restore and Build. The candidate used a disk cache, primed repository setup with `aquery`, and selected the same SDK archive through the product's `dotnet_bootstrap` repository so direct and package analysis shared one Sync configuration. The candidate's .NET 11 Sync reused the cached ProjectSync bootstrap.

To repeat, use each revision's [10.0.0](../examples/source-runtime-app/README.md#linux-arm64-with-bazel) and [11.0.0](../examples/standalone-runtime-11/README.md) example on the pinned guest. Set `base` to a fresh output base per example and revision, `repo_cache` to a populated repository download cache, and `logs` to a directory for the run's logs and profiles.

```bash
flags=(--jobs=2 --lockfile_mode=off --repo_contents_cache=
  --repository_cache="$repo_cache" --remote_cache= --disk_cache=)
measure_phase() {
  local phase=$1 target=$2
  shift 2
  time bazelisk --output_base="$base" build "@dotnet//:$target" \
    "${flags[@]}" "$@" --profile="$logs/$phase.profile.gz" \
    --execution_log_json_file="$logs/$phase.execution.json"
}

mkdir -p "$logs"
measure_phase sync sync
measure_phase restore restore
bazelisk --output_base="$base" shutdown
measure_phase graph graph --output_groups=+diagnostics
measure_phase noop graph --output_groups=+diagnostics
```

For the projected run, keep Bazel running after Restore and set `--disk_cache` to a shared fresh cache. Add `--extra_toolchains=@@rules_msbuild++dotnet+dotnet_bootstrap//:sdk_registered` to the build and the preflight `aquery` of Sync and package dependencies. Request `+restore_src,+restore_eng,+build_src,+build_eng,+root_files,+projection_inventory` as additional Sync output groups. Compare parsed contracts and hash inventories after the build.

Same-guest read-only recovery took 101.64 and 102.78 s with seven cache hits per runtime. The CoreCLR-only edit took 146.94 and 150.08 s with one projection spawn and six hits. These are separate controls on the projected managed graph. See [qualification and product scope](support.md#standalone-coreclr-with-bazel).

## Graph benchmark controls

On Debian 13 ARM64, Bazel 9.4.0 and SDK 11.0.101 ran the [managed controls](../benchmarks/README.md#synthetic-controls). Run `bash scripts/managed.sh tests/graph_build/Benchmarks/Benchmarks.csproj` with the arguments below. Use fresh output directories.

| Control | Observed result |
| --- | --- |
| `synthetic-edits DIR` | The four-project fixture selected SDK 10.0.405 for both engines. Reference hashes matched across all five cases and changed only for the API edit. Implementation hashes differed between roots but changed in both engines on body, resource and API edits. The Bazel no-op executed no graph. |
| `qualification DIR --width 2 --depth 1 --samples 2 --baseline-runner DLL --candidate-runner DLL` | Two alternating pairs using the same ProjectSync DLL produced identical JSON and Starlark. This checks repeatability. The self-test also rejects a simulated mismatch. |
| `incremental DIR --projects 7` | The no-op spawned no actions. A fresh read-only consumer recovered four actions with zero uploads and matched all 51 files. Body and membership edits each ran seven compiler tasks. The seed's peak sample included 11 processes, with compiler RSS separated from the Bazel and .NET hosts. |
| `self-test` | Verified child exit 37, overlapping descendant memory, compiler attribution, deterministic payloads and simulated write refusal. The worker returned `ENOTSUP` for fs-verity, so kernel enforcement remains unverified. |

See the [RSS sampling limits](../benchmarks/README.md#build-time-graph-controls). Historical macOS sampling requires [the previous driver](https://github.com/keegan-caruso/msbuild-bazel/tree/55a69e0a3a51d872fca17b530202d2292c92a9e9/tests/graph_build/Benchmarks).

On macOS ARM64 with SDK 11.0.100, the [managed driver](../benchmarks/README.md#managed-graph-benchmarks) passed `synthetic --projects 3 --samples 1` with authored and generated conservative contracts. In `lanes`, two edits each with warm and clean MSBuild matched graph outputs by path and SHA-256. Restore was timed separately. The `publish --width 3 --kib 3 --split` fixture matched the previous generator at `aa338c15` across 104 files, comparing parsed JSON and Starlark and all other bytes directly. These controls check the harness and leave full SDK production and HTTP recovery timings at their recorded revisions.

## Build-time contracts and scoped groups

The [incremental benchmark](../benchmarks/README.md#build-time-graph-controls)
puts projects under `src/` by default. Use `--flat-workspace` on both commands
to reproduce the historical layout with one root directory per project.

On macOS ARM64 with Bazel 9.4.0 and SDK 11.0.101, the [incremental driver](../benchmarks/README.md#build-time-graph-controls) passed with `--projects 7`. The whole graph recorded a Sync action span and seven compiler tasks on the seed and both edits. The no-op spawned nothing. Read-only recovery hit all four actions and matched all 51 files. The recovered Sync also appeared in the trace, so use the execution log to identify cache hits. These are correctness checks.

At `c5df7292` on macOS ARM64 with Bazel 9.3.3 and SDK 11.0.100, whole and
grouped runs passed with `--projects 7` in both layouts and with
`--projects 73 --feed LOCAL` in the nested layout. Each used `--warm-noops 5`.
All 30 warm samples recorded zero spawns. Within each pair, all 16 or 149
delivered files matched by path, hash and mode in every phase. Each grouped
body edit compiled only the edited leaf. These runs checked correctness.

Two synthetic C# fan-outs ran on the same macOS ARM64 MacBook Pro with Bazel 9.3.3, SDK 11.0.100, batch Bazel with `--jobs=2`, single-node MSBuild and warm repository downloads. Each mode seeded its own loopback HTTP cache and recovered in a fresh output base with uploads disabled. The 73-project Iced 1.17.0 fixture used one commit (`77637b46`). The package-free 1,000-project runs used different revisions (whole `ecdd9fec`, scoped `3fba341c`) and overlapped other tests. Each wall time is one sample including Bazel startup and analysis.

The whole graph ran full qualification. Both scoped fixtures isolated `Leaf1` in its own group, built each branch separately and used portable Restore. The scoped 73-project run used strict reference inference. The larger fixture retained embedded resources and mappings, so its scoped Sync used source contents.

| Case | 73 projects, wall s (whole / scoped) | 73 projects, Build compilers (whole / scoped) | 1,000 projects, wall s (whole / scoped) | 1,000 projects, Build compilers (whole / scoped) |
| --- | ---: | ---: | ---: | ---: |
| Clean build | 83.09 / 104.13 | 73 / 73 | 1,012.37 / 611.95 | 1,000 / 1,000 |
| No-op | 3.03 / 3.15 | 0 / 0 | 4.87 / 6.39 | 0 / 0 |
| Read-only HTTP recovery | 3.47 / 4.57 | 0 / 0 | 7.20 / 13.00 | 0 / 0 |
| Private body edit | 77.57 / 4.61 | 73 / 1 | 1,069.44 / 52.19 | 1,000 / 1 |
| Add a C# file | 77.58 / 22.92 | 73 / 9 | 1,090.10 / 55.25 | 1,000 / 33 |

Whole-graph Sync also compiled every project on the clean build and each edit. Scoped Sync compiled nothing. Both no-ops executed zero actions. Recovery hit all 5 whole and 49 scoped spawns at 73 projects and all 4 whole and 140 scoped spawns at 1,000 projects, with zero uploads. The app ran with the expected output in every phase, and all delivered Entry files matched by path, SHA-256 and Unix mode (149 and 2,002 files per phase).

The 73-project body edit reused all Sync and Restore actions and took about 1/17 of the whole-graph time. The 1,000-project body edit reran three Sync and three Restore actions and took about 1/20 of the whole-graph time. Each source addition recompiled the leaf, its branch and Entry. The scoped clean build took 25% longer at 73 projects, missing the 5% clean-build regression target, and took 40% less time at 1,000 projects. Read-only cache recovery took longer with groups in both fixtures.

In the separate group recovery control, adding an independent project compiled only itself. Adding a referenced project compiled that project and its new consumer. See the [group validation record](support.md#bazel-only-graph-validation).

The current `incremental` driver writes commands, execution logs and compressed Bazel traces. The historical 1,000-project cold Sync took 502 s, including 464 s for its private Build. The current trace reports the enclosing action only. See the [reproduction commands and report format](../benchmarks/README.md#build-time-graph-controls).

### Batch and persistent-server no-ops on macOS ARM64

The earlier paired probe at `a879e842` used a locked 73-project Iced 1.17.0 fixture, Bazel 9.3.3 and SDK 11.0.100. The whole and scoped builds seeded separate Bazel servers with two jobs and single-node MSBuild. The probe set `--disk_cache=` and `--remote_cache=` and ran one untimed build per target set. It then measured Bazelisk client wall time with execution logging enabled and JSON trace profiles and RSS sampling disabled. The batch medians exclude the initial invocation that shut down the server. Every no-op recorded zero spawns.

| Bazel mode | Targets | Samples | Median (ms) | p95 (ms, nearest rank) |
| --- | --- | ---: | ---: | ---: |
| Batch | Whole graph, `//:graph` | 3 | 2,703 | — |
| Batch | Scoped graph, all 12 targets | 3 | 2,764 | — |
| Persistent server | Whole graph, `//:graph` | 25 | 98.52 | 119.22 |
| Persistent server | Scoped graph, all 12 targets | 25 | 106.87 | 123.88 |
| Persistent server | Scoped graph, `//:delivery` | 25 | 100.55 | 114.27 |

On the scoped server, building `//:global.json` took 94.47 ms at the median of 10 reference runs. Three separate all-target scoped profiles recorded median spans of 31 ms for `handleDiffs`, 12 ms for `detectModifiedOutputFiles` and 18 ms for `Launch Blaze`.

An ordered scoped-server control recorded medians of 107.5 ms with default settings, 101.0 ms with `--watchfs` and 100.6 ms after disabling it again (25, 25 and 10 samples). The run order leaves the effect of file watching unresolved.

To reproduce the persistent-server probe, start from each fixture's `seed.command.json`, select a fresh output base, remove `--batch` and the `--remote_*` options, then set `--remote_cache=` and `--generate_json_trace_profile=no`. Keep the same output base through seed, warmup and repeated builds. Give each build a separate `--execution_log_json_file` path. The managed `incremental --warm-noops` option uses the standard read-only loopback cache configuration and also verifies staged output parity. See the [benchmark commands](../benchmarks/README.md#build-time-graph-controls).

#### Package-free no-op scaling

**Effect of workspace layout.** Bazel 9.3.3 recreates top-level source links
when preparing the execroot. In a separate 1,000-project staged group experiment
on macOS ARM64 (`fd547bd3`, SDK 11.0.100, 34 separate Restore actions), the
projects stayed under `src/` throughout. Adding 999 empty directories at the
workspace root increased the median warm build from 232 to 309 ms. Removing
them brought it back to 225 ms. Each phase used 25 samples on the same server
with zero spawns. Separate profiles measured about 1, 84 and 4 ms respectively
in `preparingExecroot`. This experiment used a prototype Restore layout.
The table below reports the earlier flat workspace measurements.

The matched probe at `eac26859` generated fresh 73- and 1,000-project package-free C# fixtures on the same ARM64 MacBook Pro with Bazelisk 1.29.0, Bazel 9.3.3 and SDK 11.0.100. Each size used the same fan-out generator for its whole and scoped builds, with separate fresh output bases, two Bazel jobs and single-node MSBuild. Each seed compiled every project. Input hashes matched at both sizes, and all 148 and 2,002 Entry files matched by path, SHA-256 and Unix mode.

The runs used the cache and timing flags above. Each persistent target set had one discarded warmup and kept the seed's server PID. Each batch series began after an explicit server shutdown and a discarded batch sample. All no-ops recorded zero spawns. The table shows median and nearest-rank p95 in milliseconds.

| Mode and targets | Samples per size | 73 projects, client wall | 1,000 projects, client wall | 73 projects, Bazel elapsed | 1,000 projects, Bazel elapsed |
| --- | ---: | ---: | ---: | ---: | ---: |
| Persistent, whole `//:graph` | 25 | 98.37 / 123.36 | 321.80 / 333.33 | 80 / 102 | 304 / 314 |
| Persistent, scoped all (12 / 35 targets) | 25 | 107.72 / 134.19 | 342.76 / 366.16 | 89 / 114 | 324 / 346 |
| Persistent, scoped `//:delivery` | 25 | 101.82 / 107.58 | 337.63 / 341.23 | 84 / 90 | 319 / 323 |
| Persistent, whole server `//:global.json` | 10 | 85.39 / 99.55 | 188.69 / 346.61 | 67 / 81 | 170.5 / 327 |
| Persistent, scoped server `//:global.json` | 10 | 96.37 / 98.83 | 327.45 / 334.96 | 78 / 81 | 309.5 / 316 |
| Batch, whole `//:graph` | 3 | 2,673.28 / 2,685.95 | 3,502.39 / 3,524.00 | 2,254 / 2,272 | 3,083 / 3,109 |
| Batch, scoped all | 3 | 2,809.33 / 2,866.47 | 3,909.54 / 4,236.68 | 2,374 / 2,463 | 3,481 / 3,822 |

Median persistent graph and delivery requests took 3.2–3.3 times as long at 1,000 projects as at 73. Batch graph medians grew by 31–39%. At 1,000 projects, the warm graph requests took about one-eleventh of their batch wall time. Selecting only `//:delivery` on the scoped server saved 5 ms at the median.

Three diagnostic traces per target set ran after the timed samples. The first followed a target switch and the whole-graph output scan in that trace took 2 ms at 1,000 projects. In the two same-target traces, median `detectModifiedOutputFiles` grew from 11 to 131 ms for the whole graph and from 14 to 148 ms for all scoped targets. Median `preparingExecroot` rose from 6–7 ms to 83–88 ms, and `handleDiffs` rose from 30–41 ms to 53–54 ms. The scoped server still spent about 149 ms in `detectModifiedOutputFiles` for `//:global.json` at 1,000 projects, so that reference request includes work on the already loaded output base. These are inclusive trace spans. The fixture grew in projects, groups and artifacts together, on one host.

### Selected project output layouts

With the pre-fix staging implementation measured below, selecting only Entry's runtime directory did not give a repeatable no-op improvement. The [output selection option](api.md#compile-and-run-groups) remains experimental, and omitting it continues publishing all project layouts. The later [private staging comparison](#private-staging-for-selected-output-files) holds selection fixed and changes how its exact products are published.

At `34419dbb`, the corrected package-free 1,000-project `src/` fixture used 34 groups on the same macOS ARM64 MacBook Pro, Bazel 9.3.3, SDK 11.0.100, two jobs and single-node MSBuild. Each pair used identical rules and inputs. The only difference within each pair was `output_layouts`. The original Restore layout and the IG23 flat owned-assets prototype were measured separately. The flat Restore patch remains a local experiment and is not part of the default implementation.

| Restore layout | Request | Full, median / p95 (ms) | Entry only, median / p95 (ms) | Paired median saved (ms) | Faster pairs / 30 |
| --- | --- | ---: | ---: | ---: | ---: |
| Original | All 35 targets | 336.72 / 349.60 | 338.66 / 348.34 | -1.43 | 12 |
| Original | Delivery | 333.74 / 337.90 | 335.54 / 342.05 | -2.82 | 13 |
| Flat prototype | All 35 targets | 270.62 / 281.34 | 268.35 / 274.35 | 2.31 | 19 |
| Flat prototype | Delivery | 267.23 / 273.05 | 265.50 / 272.06 | 1.82 | 19 |

Separate persistent servers ran serial commands with disk and remote action caches disabled and output verification enabled. Each request had six balanced warmup rounds followed by 30 balanced pairs, alternating order. Wall samples include the Bazelisk client and execution logging, exclude JSON profiling and use nearest-rank p95. Twelve separate balanced all-target profile pairs measured inclusive main-thread spans. All 336 warmup, measured and profiled repeats recorded zero spawns and retained their server PID. Changing the flat managed producers from HTTP caching to caches off reran actions, so those commands were preserved as untimed cache-off seeds and their outputs were reverified before warmups. The original Restore pair used fresh cache-off seeds directly.

| Restore layout | Output verification, full / selected (ms) | `statFiles`, full / selected (ms) | Graph output files, full / selected | Bytes, full / selected (MiB) |
| --- | ---: | ---: | ---: | ---: |
| Original | 225.62 / 227.18 | 224.36 / 225.85 | 14,261 / 12,265 | 126.94 / 126.23 |
| Flat prototype | 158.38 / 155.35 | 156.97 / 154.05 | 11,168 / 9,172 | 102.35 / 101.65 |

Counts include Sync, contracts, Restore, Build diagnostics and delivery. They exclude tool bootstraps and private staging. Declared trees fell from 1,069 to 70 in each layout. Omitting 999 library directories removed 999 metadata files plus 997 copy indexes and roughly 720 KiB before diagnostic differences. All 3,000 individual implementation, reference and symbol files remained identical, as did all 2,002 delivered paths, hashes and Unix modes. The 3,000 owned Restore assets also matched across modes and layouts. These are the owned subset of the original 6,093 files and all 3,000 flat files.

Both flat arms passed the managed five-phase check against the IG21 whole-graph outputs with fresh HTTP caches. Each seed compiled 1,000 projects, the body edit compiled only Leaf1 and the source addition compiled 33 projects. Both no-ops recorded zero spawns, and read-only recovery hit 140/140 actions with zero uploads. Full / selected one-off wall times were 563.12 / 566.03 s for seed, 9.77 / 8.90 s for recovery, 44.13 / 46.59 s for the body edit and 51.00 / 50.57 s for source addition. The original Restore pair checked seed and delivery parity. Only no-ops were repeatedly timed. These results cover one package-free fixture and host. They do not qualify package-backed projects or other platforms.

Use the [benchmark guide](../benchmarks/README.md#managed-graph-benchmarks) for pinned tool prerequisites, then run these managed fixture checks.

```sh
report=$(mktemp -d)
bash scripts/managed.sh tests/graph_build/Benchmarks/Benchmarks.csproj incremental "$report/whole" --projects 1000
bash scripts/managed.sh tests/graph_build/Benchmarks/Benchmarks.csproj incremental "$report/full" --projects 1000 --grouped --compare "$report/whole"
bash scripts/managed.sh tests/graph_build/Benchmarks/Benchmarks.csproj incremental "$report/selected" --projects 1000 --grouped --entry-layout-only --compare "$report/whole"
```

For paired timing, retain both grouped producer bases and follow the persistent-server command method above using each `seed.command.json`. Treat the first cache-off invocation as an untimed seed, verify the delivered hashes and modes, then use six warmup rounds, 30 alternating pairs and separate profiles. Keep the original Restore comparison separate from any flat prototype patch. Retained commands, traces, verifiers and inventories are under `.cache/qualified-artifacts/incremental-80559c47/ig28/` in the qualification workspace.

### Private staging for selected output files

The previous implementation moved individual products through `other/` and left empty parent directories behind. Publishing those files directly reduced warm no-op medians by 44% when `output_layouts` omitted library layouts. The default still publishes every layout through its existing path. This experiment measures no speedup for that unchanged default.

The retained IG28 selected producer at `34419dbb` and the staging change at `76aee0d0` used the same package-free 1,000-project `src/` fixture, 34 groups and original Restore layout with 6,093 loose files. Both selected only Entry's complete runtime directory and retained the same assembly products. These runs used the same macOS ARM64 MacBook Pro, Bazel 9.3.3, SDK 11.0.100, two jobs and single-node MSBuild. They include neither the flat Restore prototype nor the grouped reference-manifest experiment.

| Request | Pre-fix selected, median / p95 (ms) | Direct staging, median / p95 (ms) | Paired median saved (ms) | Faster pairs / 30 |
| --- | ---: | ---: | ---: | ---: |
| All 35 targets | 339.53 / 351.98 | 190.57 / 203.02 | 146.49 | 30 |
| Delivery | 335.19 / 339.92 | 187.19 / 193.73 | 148.12 | 30 |

Separate persistent servers ran serial cache-off commands with output verification enabled. Each request used six balanced warmup rounds and 30 alternating pairs. Wall times include Bazelisk and execution logging, exclude profiling and use nearest-rank p95. Twelve separate balanced all-target profile pairs measured inclusive main-thread spans. All 168 repeats recorded zero spawns and retained their server PID. An untimed cache-off baseline prime also executed zero spawns. The fresh prototype seed compiled all 1,000 projects with the same 140-spawn distribution as the retained baseline seed.

| Metric | Pre-fix selected | Direct staging |
| --- | ---: | ---: |
| Median output verification (ms) | 227.08 | 75.85 |
| Median `statFiles` (ms) | 225.58 | 74.52 |
| `other/` directories, including 34 roots | 8,067 | 42 |
| All Build and Restore directories, including roots | 24,360 | 16,335 |
| Declared Build and Restore files | 10,161 | 10,161 |

Before and after timing, all 10,093 non-diagnostic declared Build/Restore files matched by path, SHA-256 and Unix mode, as did all 2,002 delivered files and 102 Sync/contract files. Together they account for all 12,197 non-diagnostic exports. These declared file counts exclude 34 Bazel `*-0.params` files present on disk but absent from the export manifests. All 68 diagnostic report paths and modes remained present. Report timing, allocation and private-workspace values differ. Normalized compiler projects, evaluated project counts, intermediate ownership and operation counts matched across all 34 groups. Exactly 8,025 synthetic directories disappeared, with every other directory retained. Full-layout Entry remained unchanged. These results cover selected layouts on one package-free fixture and host. They do not qualify package-backed performance or other platforms.

Use the [selected-layout fixture commands](#selected-project-output-layouts) and persistent-server pairing method above with identical `--entry-layout-only` fixtures on both revisions. Retained commands, traces, full report JSON, verifiers and inventories are under `.cache/qualified-artifacts/incremental-80559c47/ig32/` in the qualification workspace.

### Deferred grouped products

[Grouped builds](design.md#partitioning-split-outputs-and-invalidation) defer compiler staging arguments and full-layout manifests to execution. The comparison below predates deferred launcher manifests and shared source sets.

On macOS ARM64, Bazel 9.3.3 and SDK 11.0.100, we compared `74bdc1f4` with the deferred implementation at `03dc3280`. Each fixture used two persistent servers, two jobs, single-node MSBuild, separate Restore and only the entry project's complete runtime layout. We ran eight warmup pairs and 20 measured pairs, alternating the order. A distinct `--define` value forced reanalysis, followed by the identical command for the unchanged control. Every `build --nobuild` executed zero actions. The paired change is the median difference in client wall time for forced reanalysis.

| Fixture | Publication JSON bytes, before → after | Median Bazel analysis, before → after | Paired wall change | Faster pairs |
| --- | ---: | ---: | ---: | ---: |
| 1,000 projects, 34 groups, depth 3 | 3,287,009 → 352,681 | 163 → 153.5 ms | −8.25 ms | 19/20 |
| 80 projects in a chain of 80 groups | 304,291 → 36,735 | 138.5 → 125.5 ms | −14.92 ms | 20/20 |

Unchanged analysis stayed at a median of 2 ms throughout. These measurements exclude build execution and output verification. They establish no full-build no-op or memory improvement. Input and output paths matched for all 247 actions in the 1,000-project fixture and all 569 in the chain. Expanding the new plans with the fixture bindings reproduced all 66,202 and 6,320 candidate paths. Staging pairs and layout entries matched, allowing for reordering. Action keys may change.

Use the [selected layout fixture](#selected-project-output-layouts) with the same sources in two workspaces. Run the grouped seed's full target list with `--nobuild --disk_cache= --remote_cache= --define=IG41_REANALYSIS=sample_00`, repeating each sample before changing its number. The chain uses one project per group with a reference to the preceding project. The qualification workspace retains both drivers, command lines, action comparisons and build events under `.cache/qualified-artifacts/incremental-80559c47/ig41/`.

Separate SDK checks on the same Mac passed with `bazelisk test //tests/integration:group_builds //tests/integration:locked_group_builds //tests/integration:group_recovery --jobs=2 --local_test_jobs=1 --test_output=errors`. An independent addition compiled only the new project. A referenced addition compiled the new project and the app. With all conditional references inactive, the selected copy index was empty and delivery matched the whole graph. A fresh output base recovered 23/23 actions from read-only loopback HTTP with no uploads. All 59 files matched by path, digest and mode. These checks cover small grouped graphs on one host.

### Shared rule metadata and launcher arguments

On macOS ARM64 with Bazel 9.3.3 and .NET SDK 11.0.100, we compared `9bef5598` with `188dbcef`. The first two fixtures repeat the [grouped product comparison](#deferred-grouped-products). The third adds 32 `msbuild_graph_test` targets using MTP, all selecting the entry project from the same split Build. The 35, 81 and 67 top-level targets respectively were analyzed without executing tests or compiling projects.

| Workload | Median forced analysis, ms | Paired change in forced wall time, ms | Median unchanged client wall, ms | Median post-GC heap, MB |
| --- | ---: | ---: | ---: | ---: |
| 1,000 projects in 34 groups | 152.5 → 88.5 | −65.19 | 85.04 → 83.76 | 65 → 66 |
| 80 projects in a chain | 129 → 92 | −39.28 | 71.58 → 72.07 | 57 → 57 |
| 1,000 projects plus 32 overlapping tests | 224 → 99 | −125.27 | 84.60 → 86.93 | 67 → 67 |

Forced reanalysis finished sooner in all 60 pairs. Unchanged analysis stayed at a median of 2 ms in every case. Client wall time for unchanged commands moved in both directions. This experiment shows no consistent no-op or retained-heap improvement. It excludes execution and output verification.

**Timing.** Use separate workspaces and output bases for the two revisions. Keep one server per arm and fixture with `--host_jvm_args=-Xmx2048m --max_idle_secs=3600`. Run `bazelisk build --nobuild --jobs=2 --disk_cache= --remote_cache= --generate_json_trace_profile=no` on the same target lists. Change `--define=IG53_REANALYSIS=sample_00` for each pair and repeat the identical command for its unchanged control. Alternate arm order for eight warmup and 20 measured pairs. Build events verified zero executed actions, reconfiguration on each changed value and none on each repeat.

**Memory.** In a separate run, start three fresh servers per arm and fixture. After one analysis-only build per server, use `bazelisk info used-heap-size-after-gc server_pid` with the same startup options. The table gives the median of three rounded whole-server readings. These readings cannot isolate per-rule allocations, peak memory or process RSS. Capture a separate `--profile` trace on the last server after sampling.

**Parity.** The same 247, 569 and 477 actions retained their input and output paths. A separate aspect requested the JSON files so their contents could be checked even when `aquery` omitted the deferred writes. All 485 JSON files matched after parsing and treating staged source membership as unordered. Sync source arguments changed order without changing membership. The qualification workspace retains commands, traces, events and comparisons under `.cache/qualified-artifacts/incremental-80559c47/ig53/`.

**Execution.** The integration checks at `2689b087` and `e1169221` used the same production rules. Run `bazelisk test //tests/integration:group_recovery --jobs=2 --local_test_jobs=1 --test_output=errors` in a checkout with a disposable temporary directory outside the source tree. The unchanged build executed zero actions. Adding an independent project compiled just that project. Adding a referenced project compiled it and its new consumer. A fresh output base recovered all 23 actions via read-only loopback HTTP, matched 59 files by path, digest and mode, and uploaded nothing. This checks reuse on one host. `//tests/integration:graph_coverage` also passed with MTP and VSTest, including cached LCOV and source-path checks.

### Warm builds after the .NET 11 servicing update

On a Mac mini (macOS ARM64), the median warm no-op fell **7.7%** for all 35 targets and **7.3%** for delivery alone. The comparison used the [selected layout](#selected-project-output-layouts) with 1,000 package-free projects in 34 groups. It compares the complete pin update from `944df11b` (Bazelisk 1.29.0, Bazel 9.3.3, SDK 11.0.100) to `adaaf76c` (1.31.0, 9.4.0, 11.0.101). The fixtures use downloaded SDKs. This comparison measures the combined effect of the pin changes.

| Request | Before, median / p95 ms | After, median / p95 ms | Median paired saving, ms | Faster pairs |
| --- | ---: | ---: | ---: | ---: |
| All 35 targets | 153.56 / 166.20 | 141.78 / 160.00 | 11.32 | 27/30 |
| Delivery | 148.56 / 159.03 | 137.66 / 149.45 | 10.69 | 28/30 |

All 120 timed execution logs were empty. On each revision, all 12,163 files matched the initial build’s SHA-256 digests before and after timing. Modes stayed unchanged. Across revisions the 10,161 declared Build and Restore files and 2,002 delivered files matched in path and mode. Recompilation changed the delivered DLLs and PDBs. Both applications printed `1030` with their respective SDK hosts.

In 12 separate pairs of all-target profiles, Bazel's `handleDiffs` median dropped from 45.63 to 36.08 ms. Output verification fell from 53.78 to 51.01 ms, including 52.24 to 49.76 ms in `statFiles`. The largest measured change was in checking for input changes. Output verification still accounted for about 51 ms of a warm build.

Repeat the [direct staging experiment](#private-staging-for-selected-output-files) with the same source tree in two fresh workspaces. Select each revision's Bazelisk, `.bazelversion` and exact `global.json`. Seed each with six jobs, then use two jobs and `--local_resources=cpu=2` for six warmup pairs and 30 timed pairs per request. Collect 12 separate all-target profile pairs. Keep one server per checkout, alternate which runs first, disable disk and remote caches, and leave output verification enabled.

**Analysis and heap.** On a MacBook Pro (macOS ARM64), repeating the [analysis-only procedure](#shared-rule-metadata-and-launcher-arguments) with these pins produced the medians below. Forced analysis fell in 59 of 60 pairs. Unchanged analysis stayed at 2 ms. Each heap median covers three fresh servers per revision.

| Workload | Forced analysis, ms | Unchanged client wall, ms | Post-GC heap, MB |
| --- | ---: | ---: | ---: |
| 1,000 projects, 34 groups | 88 → 79 | 81.51 → 75.36 | 66 → 63 |
| 80 projects in a chain | 93.5 → 84 | 73.66 → 65.05 | 57 → 54 |
| 1,000 projects plus 32 overlapping tests | 99 → 90 | 84.06 → 76.79 | 67 → 64 |

Each graph referenced 4,624 distinct SDK input paths, down from 6,014. The overlap case lost five Bazel coverage-helper actions and gained shell runfiles for the 32 test launchers. All 1,288 shared actions had matching input and output paths after accounting for the SDK and shell changes. All 485 materialized JSON files matched after accounting for runtime-host versions and unordered source membership.

### SDK inputs for graph actions

Graph Build and Restore declare the SDK payload as inputs and keep the .NET host, graph runner and optional Linux helper as tools. Compared with `96de7728`, this change reduced median forced analysis of the 80-project chain from **76 to 64.5 ms**. All 20 pairs were faster, with a median paired saving of 12 ms. Unchanged analysis stayed at 2 ms.

The [analysis-only procedure](#shared-rule-metadata-and-launcher-arguments) ran on macOS ARM64 with Bazelisk 1.31.0, Bazel 9.4.0 and the downloaded .NET SDK 11.0.101. All 569 actions retained their input paths, output paths and arguments. All 243 generated JSON files matched after parsing. These timings exclude execution and output verification.

### Deferred grouped selection and shared SDK classification

On macOS ARM64, `b88caecf` and `84d69149` used Bazel 9.4.0, Bazelisk 1.31.0 and the downloaded .NET SDK 11.0.101. The candidate defers grouped selection, shares SDK classification between the toolchain and runner, and forwards runtime and bootstrap inputs as depsets. The [analysis-only procedure](#shared-rule-metadata-and-launcher-arguments) used eight warmup and 20 alternating measured pairs per workload. Times are medians of Bazel's analysis phase.

| Workload | Forced analysis, ms | Faster pairs | Unchanged analysis, ms |
| --- | ---: | ---: | ---: |
| 1,000 projects, 34 groups | 79 → 68 | 19/20 | 2 → 2 |
| 80 projects in a chain | 84.5 → 67 | 20/20 | 2 → 2 |
| 1,000 projects plus 32 overlapping tests | 89 → 73 | 19/20 | 2 → 2 |

Forced analysis was faster in 58 of 60 pairs. An independent `cquery` on the chain found one configured SDK classification target shared by the runner and toolchains.

All 1,288 actions kept their input and output paths. All 485 materialized JSON files matched after parsing and sorting only the grouped selection's project list. The analysis timings exclude execution and output checking.

**Warm builds.** On a separate 12-project chain, the median unchanged build took 83.53 → 82.92 ms. The candidate was faster in 15 of 30 pairs, with a median paired saving of 0.05 ms. This shows no consistent no-op improvement. All 12 selected contracts matched byte for byte across revisions. The separate `//tests/integration:group_recovery` check recovered six Sync and six Build actions from a read-only cache on the same host and matched 59 output files.

Use the same chain setup with 11 libraries and one application. Request all 12 builds and the delivery layout together with two jobs, disk and remote caches off and output checking enabled. Prime each server, then alternate the order for six warmup and 30 timed pairs. All 60 timed execution logs were empty. Bazel reported one internal action per build. Each revision retained the same digests and modes for 432 files across timing.

### JSON-only contract preparation

On macOS ARM64, `ebc85e7c` compared JSON-only Sync with the original-Restore, selected-publication control at `1c648e8e`, before direct output staging. Both used the same 1,000-project `src/` fixture, 34 separate Restores, Bazel 9.3.3, SDK 11.0.100 and two jobs. The baseline reused its retained producer. Only the candidate was seeded fresh. Caches were off. Six balanced warmup rounds preceded 30 balanced timing pairs per target set, with 12 separate all-target profile pairs.

| Target set | Baseline median / p95 (ms) | JSON-only median / p95 (ms) | Paired median / p95 difference (ms) | Faster pairs |
| --- | ---: | ---: | ---: | ---: |
| All 35 targets | 340.03 / 345.88 | 323.02 / 334.29 | -16.45 / +1.19 | 28/30 |
| Delivery | 332.09 / 339.74 | 320.39 / 325.21 | -11.55 / +12.43 | 25/30 |

All repeats recorded zero spawns with stable server PIDs. All 34 JSON contracts matched byte for byte. All 2,002 delivered paths, hashes and modes matched. Sync files fell from 68 to 34, removing 5,704,606 bytes of Starlark sidecars. Separate same-target profile medians (11 samples) reduced output verification from 225.03 to 211.03 ms and `statFiles` from 223.75 to 209.79 ms.

All 150 analysis tests, `managed_PreparedInputs`, `project_groups`, `nuget_update` and `group_qualification` passed on this host. `cached_sync` was skipped by its Linux ARM64 constraint. Explicit and prepared publishers retain both files. This result covers original Restore with selected publication. It does not measure cold Sync speedup, flat Restore, or fresh-cache recovery. The saving must not be added to the separate direct output staging result. Raw [incremental driver](../tests/graph_build/Benchmarks/Incremental.cs) commands, paired traces and inventories are preserved outside Git under `incremental-80559c47/ig30`.

## Bazel-only recovery after project-cache retirement

73-project locked Iced fixture on Mac mini (macOS ARM64, `--jobs=4`, 1 run per case, loopback HTTP cache, **baseline `a7c8635` / retirement `389ad528`**). Replacing `no-remote` with `no-remote-exec` let direct partitions recover from HTTP instead of recompiling all 73 projects:

| Plan | Seed (s) | Fresh recovery (s) | No-op (s) | Body edit (s) | API edit (s) | Recovery graph hits |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 10 direct | 26.78 / 26.20 | 19.74 / **5.27** | 2.46 / 2.29 | 7.12 / 7.48 | 8.20 / 7.17 | 0 / **10** |
| 10 staged | 29.36 / 28.05 | 5.31 / **5.38** | 2.38 / 2.28 | 8.47 / 7.89 | 9.41 / 7.51 | 10 / **10** |
| 12 split | 26.56 / 25.97 | 19.65 / **5.28** | 2.46 / 2.30 | 4.13 / 4.59 | 5.96 / 5.13 | 0 / **12** |

All 8,700 paired path/SHA-256/mode checks matched (580 files/case). Recovery ran 0 compiles on retirement; body/API edits compiled 8/8 (10 groups) or 1/2 (12 split). For current [locked fixture runs](../benchmarks/README.md#managed-graph-benchmarks), use `bash scripts/managed.sh tests/graph_build/Benchmarks/Benchmarks.csproj recovery "$work" "$evidence"`.

### Inferred locked graph defaults

`recovery --defaults` compares explicit 10-group staged + `cache_restore` vs. automatic inferred defaults (10 direct groups on macOS ARM64) with released native helpers:

| Case | Wall s (staged / default) | Bazel peak MiB | Spawns | Logical inputs GB |
| --- | ---: | ---: | ---: | ---: |
| Seed | 25.16 / 24.79 | 500 / 512 | 16 | 8.80 / 8.77 |
| Fresh HTTP consumer | 5.17 / 5.19 | 634 / 649 | 16 | 8.80 / 8.77 |
| No-op | 2.26 / 2.26 | 341 / 367 | 0 | 0 / 0 |
| Body / API edit | 7.34 / 7.41 and 7.01 / 6.96 | 429 / 416 and 413 / 419 | 2 | 0.73 / 0.73 |

All 5,800 file comparisons matched across native and managed helpers; managed helpers used 17 spawns (extra ArtifactTools bootstrap) with mixed wall/memory direction.

### Stable Linux partitions

Historical [Bubblewrap graph driver](https://github.com/keegan-caruso/msbuild-bazel/tree/e798193b) on Ubuntu 26.04 ARM64 (4 CPUs / 6 GiB, `--jobs=2`, `DOTNET_PROCESSOR_COUNT=2`, `recovery --stable`). Each executing graph ran its own Restore.

| Groups | Seed (s) | Recovery (s) | No-op (s) | Body (s) | API (s) | Body / API compiles |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 10 | 51.21 | 37.28 | 2.91 | 10.09 | 13.28 | 8 / 9 |
| 12 split | 48.45 | 37.33 | 2.82 | 5.84 | 11.85 | 1 / 3 |

## Profiling a smaller graph

22-project C# fan-out on macOS ARM64 (`--jobs=2`, synthetic profile weighting 5,000 body edits on `Leaf1_0`): repeated private-method edits fell from **6.01 / 6.07 / 6.75 s** (whole graph) to **1.45 / 1.37 / 1.42 s** (isolated leaf partition, 1 graph action). Sequential seed took 8.19 s whole vs. 11.52 s split; validate clean-build tradeoff per graph (`bazelisk test //tests/suites:managed_Partitions`).

## Upstream onboarding and ASP.NET Core build

Single sequential runs on macOS ARM64 (Bazel 9.3.3, SDK 11.0.100, `--jobs=2`, local downloads warm).

- **ASP.NET Core `CustomBindingExample`** (adapted `net10.0` → `net11.0`, empty feed): `.NET CLI` vs. `Bazel`: first build **1.26 s vs. 5.94 s** (includes runner bootstrap, excludes 9.22 s `init`), no-op **0.74 s vs. 0.24 s** (0 spawns), greeting edit **0.78 s vs. 2.40 s** (`MSBuildGraph` + `MSBuildGraphRuntime`). All 5 HTTP responses matched; edited DLL matched CLI byte for byte when CLI disabled shared compilation and applied matching `PathMap`.
- **Onboarding probes:** On unmodified checkouts, Dapper, FluentValidation, Serilog, Humanizer, and Roslyn hit SDK mismatch and/or required a NuGet lock; `dotnet/runtime` `System.Collections` hit SDK mismatch (`12.0.100-alpha`).

### Upstream libraries, mappings, and solutions

| Target (macOS ARM64, `--jobs=2`) | Projects | Locked archives | First build | No-op (0 spawns) | Parity vs. locked CLI |
| --- | ---: | ---: | ---: | ---: | --- |
| FluentValidation (adapted `net11.0`) | 1 | 3 | 10.66 s | 0.31 s | Exact DLL + XML |
| Serilog (adapted `net11.0`) | 1 | 2 | 8.98 s | 0.29 s | Exact DLL + XML |
| <a id="dapper-with-reviewed-mappings"></a>**Dapper** (`net10.0`, [dapper.json](../tests/graph_build/upstream/dapper.json), `NBGV_CacheMode=None`) | 1 | 11 | 10.56 s | 0.31 s | Exact DLL + XML; `version.json` edit verified |
| <a id="humanizer-with-a-reviewed-target"></a>**Humanizer** (`net11.0`, [humanizer.json](../tests/graph_build/upstream/humanizer.json), `NBGV_CacheMode=None`) | 1 | 112 | 36.48 s | 0.38 s | Exact ref/XML/deps; impl matches with [ordering patch](../tests/graph_build/upstream/humanizer-ordering.patch) |
| CoreWCF Primitives / HTTP / `CoreWCF.sln` ([corewcf.json](../tests/graph_build/upstream/corewcf.json)) | 3 / 4 / 31 | 74 / 87 / 240 | 12.27 / 14.38 / 52.27 s | 0.22 / 0.31 / 0.28 s | Exact Primitives + HTTP DLLs; sandboxed tests failed on missing keychain/HTTPS cert |

### Managed desktop projects

.NET 11 library graphs on macOS ARM64 (`--jobs=2`; WPF uses host Perl and skips API validation; pins in [desktop11.md](../tests/graph_build/upstream/desktop11.md#managed-probes-on-macos-arm64)):

| Graph root | Projects | Locked archives | Build (s) | Repeat (s, 0 spawns) | Identical DLLs vs. CLI |
| --- | ---: | ---: | ---: | ---: | ---: |
| `System.Windows.Forms` | 8 | 49 | 76.73 | 0.24 | 29/32 (52/52 satellites; ILAsm timestamp diff in `Accessibility.dll`) |
| `WindowsBase` | 6 | 24 | 16.08 | 0.19 | 14/14 |
| `PresentationBuildTasks` | 1 | 9 | 7.03 | 0.20 | 14/14 |

## Historical measurements

Pre-retirement feature benchmarks (Bazel 8.8–9.3.3 prior to project-cache and worker retirement) are archived in full at [`890ad4d6`](https://github.com/keegan-caruso/msbuild-bazel/blob/890ad4d6/docs/performance.md) and [`a7c86358`](https://github.com/keegan-caruso/msbuild-bazel/blob/a7c86358984de8c60915fca651fb8a525895a0f3/docs/performance.md). Run historical commands against their recorded revisions. The retired .NET 10 JIT and connected-runtime experiment harnesses are available in the [complete `3ddc13ed` checkout](https://github.com/keegan-caruso/msbuild-bazel/tree/3ddc13ed/tests/graph_build/upstream), together with their historical `scripts/bazel-launcher.sh`; see the [qualification record](https://github.com/keegan-caruso/msbuild-bazel/blob/3ddc13ed/docs/support.md#unchanged-jit-tests).

| Archived benchmark | Key takeaway & pinned record |
| --- | --- |
| <a id="cached-package-restore"></a><a id="locked-graph-partitions"></a>Locked graph partitions & cached Restore | 73-project Iced graph: body edit 41.9 s whole → 8.2 s (10 groups); API edit 44.6 s → 10.4 s; 0 Restore on edits ([`890ad4d6`](https://github.com/keegan-caruso/msbuild-bazel/blob/890ad4d6/docs/performance.md#locked-graph-partitions)) |
| <a id="sync-without-compilation"></a>Sync without compilation (`infer_references`) | 73-project Sync 43.9 s → 12.3 s (0 compiler tasks); `.cs` body edits skip Sync ([`890ad4d6`](https://github.com/keegan-caruso/msbuild-bazel/blob/890ad4d6/docs/performance.md#sync-without-compilation)) |
| <a id="core-sdk-inputs"></a><a id="sdk-as-a-build-input"></a>Core/lean SDK inputs & `reuse_sdk_assemblies` | Combined Sync+Build 77.7 s → 42.1 s; logical Build inputs 8.54 → 4.35 GB ([`890ad4d6`](https://github.com/keegan-caruso/msbuild-bazel/blob/890ad4d6/docs/performance.md#core-sdk-inputs), [`sdk-as-a-build-input`](https://github.com/keegan-caruso/msbuild-bazel/blob/890ad4d6/docs/performance.md#sdk-as-a-build-input)) |
| <a id="locked-nuget-inputs"></a>Batch NuGet archive validation | 10-package validation: 2.46 s → 2.09 s, 10 processes → 1, 53.7 MB → 6.2 KB intermediates ([`890ad4d6`](https://github.com/keegan-caruso/msbuild-bazel/blob/890ad4d6/docs/performance.md#locked-nuget-inputs)) |
| <a id="external-project-dependencies"></a><a id="explicit-partitions"></a><a id="restore-and-evaluation-across-partitions"></a><a id="partition-costs-with-a-produced-sdk"></a>External projects, partitions & static Restore | Split-output boundaries, shared/static Restore, and produced-SDK partition costs ([`890ad4d6`](https://github.com/keegan-caruso/msbuild-bazel/blob/890ad4d6/docs/performance.md#external-project-dependencies)) |
| <a id="direct-reads-in-the-bazel-sandbox"></a>Direct sandbox reads | Direct local sandbox skipped per-action staging on macOS ARM64 ([`890ad4d6`](https://github.com/keegan-caruso/msbuild-bazel/blob/890ad4d6/docs/performance.md#direct-reads-in-the-bazel-sandbox)) |
| <a id="partition-workload-and-graph-report"></a><a id="calibrating-a-partition-profile"></a><a id="pruning-private-transitive-references"></a>Partition planner, calibration & reference pruning | Cost model, profile calibration, and `unused_inputs_list` transitive reference pruning ([`890ad4d6`](https://github.com/keegan-caruso/msbuild-bazel/blob/890ad4d6/docs/performance.md#partition-workload-and-graph-report)) |
| Scoped `dotnet/runtime` (543 configs / 481 compilations) | Independent Linux ARM64 worker recovered all build actions + 9 cached tests in **14.15 s** median (118,952 tests / 64 skips; [`890ad4d6`](https://github.com/keegan-caruso/msbuild-bazel/blob/890ad4d6/docs/performance.md#large-downloaded-sdk-graph)) |
