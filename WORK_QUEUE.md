# Production readiness work queue

Authoritative work queue: update when assigning work, changing scope, finding blockers, completing checks, or integrating changes. Keep entries small until ready; remove completed entries once changes and evidence are preserved in docs/Git.

## Current status

- Bazel owns graph and Restore cache reuse. See [migration](docs/api.md#graph-caching), [platform checks](docs/support.md#bazel-only-graph-validation) and [paired recovery measurements](docs/performance.md#bazel-only-recovery-after-project-cache-retirement).

Earlier [cache and worker checkpoints](https://github.com/keegan-caruso/msbuild-bazel/blob/81bfa632/WORK_QUEUE.md) and historical qualification at `9377a27` describe prior implementations.

**Open / deferred:**
- Full Linux cross-host graph and source-runtime recovery remain open (native cross-host tiny-action reuse and same-host Linux whole-action recovery pass).
- Historical SDK 10.0.100 archive metadata in `tests/source_sdk/pin.json` (`qualifiedSdkBundle`) remains read-only historical context; the Ubuntu 22.04 manual CI workflow and LLVM 14 NativeAOT catalog were removed.

## Agreed release scope

- Bazel **9.3.3** and SDK **11.0.100** (current `.bazelversion` / `global.json` pins; retain earlier pins for historical evidence).
- Linux ARM64 in the qualified Ubuntu 26.04 environment, with stable paths and fresh graph actions.
- Native macOS ARM64 with ordinary actions; native Linux x64 is not a launch blocker.
- Downloaded SDKs and source-built SDK/runtime workflows (define exact producer/consumer/Build/test/Pack/Publish/execution boundaries; do not infer full upstream parity or signing).
- MSBuild graph backend, declared toolchains, and explicit inputs only.
- GitHub CI is manual and requires explicit request.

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

Bazel test migration — active from c46e8410. Lead MacBook Pro /private/tmp/bazel-suites Rex session:01a281c7-7e37-7c02-a9ef-8b0e48e11e88 owns declared SDK, adapters, launcher and validation. Integrated MacBook Pro slices use /private/tmp/bazel-unit session:01a281c8-478e-7d65-800d-dc77d7054317, /private/tmp/bazel-graph session:01a281c8-0642-70ee-8d98-172939e97ac5 and /private/tmp/bazel-tooling session:01a281c8-0f67-7b3b-be76-5d93b26c330d.

Mac ARM64 passed 47 new targets. Wildcard discovery passed 128 targets after isolating the independent fixture workspaces. Linux validation on Mac mini /private/tmp/bazel-suites-linux session:01a281d3-80e3-7e53-8da2-f3b955ff7a20.

The [retirement qualification record](https://github.com/keegan-caruso/msbuild-bazel/blob/44268a02/WORK_QUEUE.md#active-work) preserves the gate sequence and evidence locations.
