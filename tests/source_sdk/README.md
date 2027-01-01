# Source SDK qualification

Pin file: [msbuild/source_sdk/pin-linux-11.json](../../msbuild/source_sdk/pin-linux-11.json) (signed VMR `d203efbc`, bootstrap SDK 11.0.100, controller SDK 10.0.405). Run on the [Debian 13 worker](../../docs/support.md#debian-13-arm64-worker-images) (4 CPUs, 12 GiB RAM, ≥60 GiB disk). See [examples/source-sdk-app](../../examples/source-sdk-app/README.md) for normal consumer usage.

## Qualification driver

```bash
driver=(bash scripts/managed.sh tests/source_sdk/Qualification/Qualification.csproj)
"${driver[@]}" self-test
"${driver[@]}" prepare "$work/workspace"     # --architecture=x64 | --sdk-zstd | --managed-only
"${driver[@]}" scenarios "$work/consumers" --workspace="$work/workspace" --output-base="$work/base" --require-source-reuse
"${driver[@]}" recover "$work/workspace" "$work/recovery" --cache="$cache" --seed-output-base="$work/base"
"${driver[@]}" fsharp "$work/fs" --cache-url="$cache"   # supports --split-fsharp
"${driver[@]}" vb "$work/vb" --cache-url="$cache"
```

Other subcommands: `inventory`, `bootstrap`, `compare`. To run the 73-project `sdk` benchmark against a prepared workspace, see [benchmarks/README.md](../../benchmarks/README.md). To compare full vs component SDK builds (`--output_groups=+profile,+modes`), run `examples/source-sdk-app` with `components = False` vs `components = True, split_fsharp = True`.

## Experimental native runtime & object probes

Run from a fresh disposable copy of [examples/source-sdk-app](../../examples/source-sdk-app/README.md) on the matching Debian 13 x64 or ARM64 worker with `$repo` pointing to this checkout (pass the SDK repo name without `@`, e.g. `dotnet`; the driver honors `RULES_MSBUILD_BAZELISK` and saves logs/digests under `<probe>/evidence`).

Pass each command below to the managed driver. For example, to check the JIT from the consumer directory, run

```bash
driver=(bash "$repo/scripts/managed.sh" tests/source_sdk/Qualification/Qualification.csproj)
"${driver[@]}" coreclr-objects dotnet jit
```

| Driver arguments | Purpose |
| --- | --- |
| `native-objects dotnet` | Per-TU `System.Native` (`pal_time.c`) edit/revert vs independent CMake builds (zero no-op actions) |
| `coreclr-objects dotnet jit\|coreclr` | Per-TU `libclrjit.so` (`jit/abi.cpp`) or `libcoreclr.so` (`vm/array.cpp`) edit/revert vs independent Ninja builds |
| `native-components dotnet host\|jit\|coreclr [--baseline=//:baseline]` | Reassembles native component into runtime via `native_runtime_candidate` and verifies loaded runtime digest |
| `runtime-views seed\|recover dotnet --cache "$cache" [--layout //:baseline] [--executor "$exec"]` | Verifies selective test reruns (`native_runtime_views`) and read-only cache recovery (stop workers before `recover`; add `--remote-download-regex '.*/baseline/.*'` on remote seeds) |
| `native-installer dotnet [--baseline=//:baseline] [--phase=...]` | Compares `System.Native` edit against a clean VMR rebuild (`system_native_parity`); four products retain static code (`singlefilehost`, `ilc`, `libaspnetcoretools.so`, `libdotnet-aot.so`) |
| `native-metrics --case LABEL WORKERS EVIDENCE_DIR [...]` | Compares wall time, critical path, action counts, and digests across probe evidence dirs (`WORKERS=0` for local sandbox) |

To verify remote JIT and CoreCLR edits against a [pinned baseline and stable compiler](../../docs/advanced.md#testing-a-runtime-edit-with-a-stable-sdk), use a fresh consumer with `@stable` and `//:baseline` for the same Linux RID.

```bash
for component in jit coreclr; do
    "${driver[@]}" coreclr-objects dotnet "$component" --test-layout=//:baseline \
        --remote_executor="$exec" --remote_cache="$cache" --remote_download_regex='.*/baseline/.*'
done
```

The remote probe requires fresh worker execution for compiles, links and independent builds. It downloads at least the top-level outputs for digest checks. With `--test-layout`, separate `tests-{clean,noop,edit}` logs record five tests against the stable compiler. Only core and web rerun on a CoreCLR edit. A JIT edit also reruns the JIT control. The driver verifies mapped library digests and checks that managed compilation stayed cached.

Pass `--strip-runtime` to both phases of `runtime-views` to strip ELF execution inputs on the pinned Debian worker. The installer and native link products retain their debug information. Request `//native_probe:stripped --output_groups=sidecars` separately for external symbols and load the matching `.dbg` with LLDB's `target symbols add`. A relink can change the build ID even when only debug information changes.

For remote runtime edits, add `--vary placement` or `--vary compression` to compare one factor at a time. Keep the SDK, toolchain, worker count and download policy fixed. Each case needs `worker-edit.json` alongside its logs.

- `placement` describes the worker hosts relative to central storage. `compression` is `none` or `zstd` on the worker CAS connection.
- `before` and `after` hold cumulative integer counters at the edit boundaries. Record worker proxy bytes on `50051-rx` and `50051-tx` separately from the scheduler, plus `worker_cpu_usec` and `server_cpu_usec`. Sum CPU across disposable workers.

The report separates worker traffic from client network counters, Bazel input estimates and file sizes summed across executed spawns. Unique bytes count each file digest once per phase. Spawn times overlap.

Key internal rules for custom probes:
- `msbuild/source_native:{system_native,coreclr}.bzl` (`system_native_objects`, `coreclr_objects`) — per-TU native compilation.
- `msbuild/source_sdk:reassembly.bzl` (`system_native_sdk`, `native_runtime_candidate`, `native_sdk_baseline`) — stages verified native edits for `system_native`, `jit`, `coreclr`, `fxr`, `policy`, `muxer`, or `host`.
- `msbuild/source_sdk:runtime_views.bzl` (`source_runtime_views`, `native_runtime_views`) — projects complete layouts or independently declared native components onto a stable compiler SDK (see [Advanced workflows](../../docs/advanced.md#testing-a-runtime-edit-with-a-stable-sdk)).

Keep experimental reassembled runtimes out of compiler toolchains and distributions; use a full VMR build for multi-component edits or ReadyToRun changes.
