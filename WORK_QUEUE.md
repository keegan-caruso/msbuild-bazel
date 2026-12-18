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
- GitHub CI runs only fast unit tests automatically on PRs to main and pushes to main.

## Phase 2 — Runtime completeness and direct layouts

All items are queued and unassigned. Start with Ubuntu 26.04 ARM64 and the [standalone CoreCLR baseline](docs/support.md#standalone-coreclr-with-bazel). The goal is an unsigned developer SDK. Keep verified downloads for official SDKs, runtimes and bootstrap inputs. Source builds should pass declared Bazel directories directly to consumers. Generate distribution archives only on explicit request.

| ID | Depends on | Work and acceptance |
| --- | --- | --- |
| P2.1 | Phase 1 | Separate bootstrap tools from the application SDK. Verify toolchain resolution without cycles or host SDK paths. A standalone runtime build must avoid the full SDK distribution build. |
| P2.2 | P2.1 | Define common SDK and runtime layout contracts for downloaded and source-built products. Check platform, versions, framework membership, provenance, executable modes, signing and ReadyToRun status. Reject mismatched products. |
| P2.3 | P2.2 | Produce reference, runtime and apphost packs from source. Build and run framework-dependent and self-contained apps with the declared packs. Check the selected files to exclude fallback to downloaded packs. |
| P2.4 | P2.3 | Build ASP.NET Core against the standalone runtime and packs. Run a web app and its tests without building the SDK distribution. Preserve the existing .NET 11 default until parity passes. |
| P2.5 | P2.2 | Expose the SDK build directory as a Bazel tree artifact and derive runtime layouts directly. Replace the current [VMR archive handoff](msbuild/source_sdk/producer.bzl). If upstream only emits an archive, adapt its output handling in this step. Verify the direct layout against the existing archive before switching consumers. |
| P2.6 | P2.3–P2.5 | Qualify the [source SDK app](examples/source-sdk-app/README.md), tests, sync, Pack and Publish. Inspect the executed actions for SDK and runtime consumers. Require zero intermediate product archives or extractions, zero warm recompiles and no producer rerun after an app-only edit. Separately request archives and compare extracted contents and modes with the layouts. Record cold time, peak disk use and independent cache recovery separately. |
| P2.7 | P2.6 | Retire redundant Python handoffs and the public `dotnet.sdk_archive` and `dotnet.runtime_archive` tags after caller migration. Cover bootstrap, F#, Visual Basic, native x64 and Windows archive tests. Preserve download integrity checks. Document the breaking change and migration before removal. |

The target public API consists of `dotnet.sdk`, `dotnet.runtime`, `dotnet.source_sdk` and `dotnet.source_runtime`. Private archive imports have no direct replacement in this design. Call out that loss of functionality in the migration guide. Keep any platform-specific setup still needed for qualification.

## Phase 3 — SDK decomposition

Queued after phase 2. Profile the upstream VMR dependency graph and separate independently cacheable SDK components. Reuse phase 2 runtime products and packs. Keep the existing full build as a correctness reference until app, test, packaging and incremental rebuild comparisons pass.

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
