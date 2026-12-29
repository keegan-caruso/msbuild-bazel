# Production readiness work queue

Authoritative work queue: update when assigning work, changing scope, finding blockers, completing checks, or integrating changes. Keep entries small until ready; remove completed entries once changes and evidence are preserved in docs/Git.

## Current status

- Bazel owns graph and Restore cache reuse. See [migration](docs/api.md#graph-caching), [platform checks](docs/support.md#bazel-only-graph-validation) and [paired recovery measurements](docs/performance.md#bazel-only-recovery-after-project-cache-retirement).

Earlier [cache and worker checkpoints](https://github.com/keegan-caruso/msbuild-bazel/blob/81bfa632/WORK_QUEUE.md) and historical qualification at `9377a27` describe prior implementations.

**Open / deferred:**
- Full Linux cross-host graph and source-runtime recovery remain open (native cross-host tiny-action reuse and same-host Linux whole-action recovery pass).
- Historical SDK 10.0.100 archive metadata in `tests/source_sdk/pin.json` (`qualifiedSdkBundle`) remains read-only historical context; the Ubuntu 22.04 manual CI workflow and LLVM 14 NativeAOT catalog were removed.

## Agreed release scope

- Use the [Bazel version](.bazelversion) and [downloaded SDK](global.json) pinned in the checkout. Retain earlier pins for historical evidence and version-specific source builds.
- Linux ARM64 in the qualified Ubuntu 26.04 environment, with stable paths and fresh graph actions.
- Native macOS ARM64 with ordinary actions; native Linux x64 is not a launch blocker.
- Downloaded SDKs and source-built SDK/runtime workflows (define exact producer/consumer/Build/test/Pack/Publish/execution boundaries; do not infer full upstream parity or signing).
- MSBuild graph backend, declared toolchains, and explicit inputs only.
- GitHub CI runs only fast unit tests automatically on PRs to main and pushes to main.

## Phase 2 — Runtime completeness and direct layouts

The Ubuntu 26.04 ARM64 [standalone runtime and web checks](docs/support.md#standalone-coreclr-with-bazel), [SDK and pack measurements](docs/performance.md#direct-source-sdk-build) and [F# and Visual Basic checks](docs/support.md#f-and-visual-basic-consumers) cover the unsigned developer workflow. See [migration](docs/api.md#migrating-archive-declarations) for the four supported declarations and removal of private archive imports. Native x64 retains its separate preparation and qualification path.

## Phase 3 — SDK decomposition

The [component SDK](docs/api.md#cache-sdk-components-separately) builds runtime dependencies, compiler dependencies and the SDK in separate Bazel actions. The [profile and cross-host disk checks](docs/performance.md#component-sdk-build), [full-build comparison](docs/support.md#component-sdk-qualification) and [standalone pack consumer](examples/runtime-packs/component/README.md) cover Ubuntu 26.04 ARM64. The full VMR build remains the default for `dotnet.source_sdk`. The optional [F# split and read-only HTTP check](docs/performance.md#independent-f-compilation-and-http-recovery) cover a fresh output base on the same Ubuntu ARM64 guest.

## Developer experience

[Initialization](docs/api.md#initialize-an-existing-project) supports NuGet, multiple projects and managed tests. See [updates and SDK upgrades](docs/api.md#refresh-a-workspace), [build diagnostics](docs/api.md#explain-an-incremental-build), [small graph measurements](docs/performance.md#profiling-a-smaller-graph) and [seven upstream probes](docs/performance.md#upstream-onboarding-and-aspnet-core-build). The [validation record](docs/support.md#application-shortcut-and-sync-diagnostics) covers the host and test scope.

## Dispatch and completion

Coordinating instance owns queue edits; agents report results for recording. Max model: Sol 6.1 (medium/large); Terra 6.1 (simple/bounded). Assign non-overlapping files and a separate worktree per change. Create one named Rex session per work item on its execution host, record host/session ID in the queue, and reuse panes. Parallelize independent work across hosts/instances without requiring full upfront design; track dependencies before dispatch.

Start with one heavy build per host (lightweight edits/reviews/checks may run concurrently). Default container budget: 4 CPUs / 6 GiB, 2 Bazel jobs, 1 local test. Check free space before heavy work; share the bounded cache instead of keeping duplicate persistent action caches; keep active outputs disposable and preserve small reports.

Statuses: `queued`, `active`, `blocked`, `review`, `done`. Before marking `done`: review diff, run checks, preserve evidence, integrate, remove clean worktree without force, and close that item's Rex session (preserve reports first). Never delete unmerged/unrelated work, sessions, or independently managed services; remove scratch outputs only after verifying ownership and preserving reports.

## Host allocation

| Host | Assignment | Resource and transport notes |
| --- | --- | --- |
| MacBook Pro | Source edits, portable checks, producer builds, integration review | 18 GiB RAM (~241 GiB free at setup). Primary checkout is the integration point. |
| Mac mini | Shared cache, native macOS independent consumers, portable checks | 16 GiB RAM (~279 GiB free). Tailscale HTTPS shared cache with zstd: 50 GiB eviction budget, 53 GiB hard cap. |
| Azure VM | Linux-specific qualification only (Ubuntu 26.04.1 x64; deallocated) | 256 GiB XFS `/build` disk (~251 GiB free). User authorizes re-enabling when needed: prepare bounded jobs first, run one at a time, preserve reports on a Mac, clean owned state, and deallocate immediately. Does not replace Ubuntu ARM64 worker release gate. |

Host addresses, service files, and client overrides stay outside Git (ignored `.cache/shared-cache/` on both Macs; user LaunchAgents require login). Linux guests require the optional host UNIX socket relay (direct guest Tailscale routing timed out). Cache retention does not replace active outputs or SDK/package acquisition.

## Active work

No active assignments. The [retirement qualification record](https://github.com/keegan-caruso/msbuild-bazel/blob/44268a02/WORK_QUEUE.md#active-work) preserves the gate sequence and evidence locations.

### Native Bazel follow-ups

The [platform checks](docs/support.md#contributor-bootstrap-on-macos-and-ubuntu-arm64) cover the migrated paths. These three replacements remain blocked.

| Item | Current behavior | Acceptance criteria |
| --- | --- | --- |
| NB02 · Windows launcher | Keep the executable copy for Windows targets. | On native Windows, compare a Bazel symlink with the installed launcher under `bazel run`, `bazel test` and direct invocation. Verify `argv[0]`, process path, sibling launch request and manifest-only runfiles. |
| NB03 · SDK and runtime archives | Keep GNU tar for directory trees. The `rules_pkg` 1.4.0 probe changed modes and flattened a symlink. | Compare extracted archives against the existing outputs. Preserve read-only runtime modes, SDK installer permissions and relative symlink targets, including those recorded at execution time. |
| NB11 · Execution requirements | Keep the nested `aquery` check. Bazel 9.4.0 omits `executionInfo` from Starlark action inspection. | Move the assertions to analysis tests once the API exposes the registered requirements. Verify `block-network` on graph and bootstrap actions and an empty set on layout. |
