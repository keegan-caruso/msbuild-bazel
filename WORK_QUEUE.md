# Production readiness work queue

Authoritative work queue: update when assigning work, changing scope, finding blockers, completing checks, or integrating changes. Keep entries small until ready; remove completed entries once changes and evidence are preserved in docs/Git.

## Current status

- Bazel owns graph and Restore cache reuse. See [reference](docs/reference.md), [concepts](docs/concepts.md), and [support and limits](docs/support.md).
- Completed PR records (`#440`–`#531`) live in Git history and local `.cache/qualified-artifacts/`. Earlier checkpoints: [`81bfa632`](https://github.com/keegan-caruso/msbuild-bazel/blob/81bfa632/WORK_QUEUE.md), [`44268a02`](https://github.com/keegan-caruso/msbuild-bazel/blob/44268a02/WORK_QUEUE.md).

## Agreed release scope

- Use the [Bazel version](.bazelversion) and [downloaded SDK](global.json) pinned in the checkout. Retain earlier pins for historical evidence and version-specific source builds.
- Linux ARM64 in the qualified [Debian 13 ARM64 worker](docs/support.md#debian-13-arm64-worker-images), with fresh graph actions.
- Native macOS ARM64 with ordinary actions; native Linux x64 is not a launch blocker.
- Downloaded SDKs and source-built SDK/runtime workflows (define exact producer/consumer/Build/test/Pack/Publish/execution boundaries; do not infer full upstream parity or signing).
- MSBuild graph backend, declared toolchains, and explicit inputs only.
- GitHub CI runs only fast unit tests automatically on PRs to main and pushes to main.

## Dispatch and completion

Coordinating instance owns queue edits; agents report results for recording. Max model: Sol 6.1 (medium/large); Terra 6.1 (simple/bounded). Assign non-overlapping files and a separate worktree per change. Create one named Rex session per work item on its execution host, record host/session ID in the queue, and reuse panes. Parallelize independent work across hosts/instances without requiring full upfront design; track dependencies before dispatch.

Start with one heavy build per host (lightweight edits/reviews/checks may run concurrently). Default container budget: 4 CPUs / 6 GiB, 2 Bazel jobs, 1 local test. Check free space before heavy work; share the bounded cache instead of keeping duplicate persistent action caches; keep active outputs disposable and preserve small reports.

Statuses: `queued`, `active`, `blocked`, `review`, `done`. Before marking `done`: review diff, run checks, preserve evidence, integrate, remove clean worktree without force, and close that item's Rex session (preserve reports first). Never delete unmerged/unrelated work, sessions, or independently managed services; remove scratch outputs only after verifying ownership and preserving reports.

## Host allocation

| Host | Assignment | Resource and transport notes |
| --- | --- | --- |
| MacBook Pro | Source edits, portable checks, producer builds, integration review | 18 GiB RAM (~241 GiB free at setup). Primary checkout is the integration point. |
| Mac mini | Shared cache, native macOS independent consumers, portable checks | 16 GiB RAM (~279 GiB free). Tailscale HTTPS shared cache with zstd: 50 GiB eviction budget, 53 GiB hard cap. |
| Azure VM | Linux/Windows-specific qualification only (deallocated) | 256 GiB XFS `/build` disk (~251 GiB free). User authorizes re-enabling when needed: prepare bounded jobs first, run one at a time, preserve reports on a Mac, clean owned state, and deallocate immediately. Does not replace Debian 13 ARM64 worker release gate. |

Host addresses, service files, and client overrides stay outside Git (ignored `.cache/shared-cache/` on both Macs; user LaunchAgents require login). Linux guests require the optional host UNIX socket relay (direct guest Tailscale routing timed out). Cache retention does not replace active outputs or SDK/package acquisition.

## Active work

### Public Starlark API simplification

All four phases merged: Tier 1 ([#529](https://github.com/keegan-caruso/msbuild-bazel/pull/529)), Tier 2 ([#531](https://github.com/keegan-caruso/msbuild-bazel/pull/531)), Phase 3 (`API03`, [#533](https://github.com/keegan-caruso/msbuild-bazel/pull/533)), and Phase 4 (`API04`, [#534](https://github.com/keegan-caruso/msbuild-bazel/pull/534)).

### Worker image minimization

WI01–WI04 and the container BUILD split are tracked in [#537](https://github.com/keegan-caruso/msbuild-bazel/pull/537). See the PR for worker, guest and SDK validation.

### Blocked follow-ups

| Item | Status | Scope | Blocker / acceptance |
| --- | --- | --- | --- |
| NB02 · Windows launcher | `blocked` | Keep the executable copy for Windows targets instead of symlink/direct launch. | Blocked on next unified `ArtifactTools` release (released `native-v0.1.1` fails bare launches; local unified build passed both copy and NTFS symlink in `.cache/qualified-artifacts/bw-e798193b/windows/nb/results.txt`). |
| NB11 · Execution requirements | `blocked` | Keep the nested `aquery` check in `//tests/integration:execution_requirements`. | Blocked on Bazel exposing `executionInfo` to Starlark analysis tests (omitted in Bazel 9.4.0). Move assertions to analysis tests once available. |
| TS05 · Drop `RULES_MSBUILD_RELEASED_GRAPH_OUTPUT` shim | `blocked` | Remove the v0.1.1 `BuildLauncher` `.stage.<random>` rename workaround in `tools/GraphBuild/Program.cs` and v0.1.1 compatibility branches in Starlark. | Blocked on releasing unified `ArtifactTools` (same gate as `NB02`). |

### Open qualification follow-ups

| Item | Status | Scope | Notes / acceptance |
| --- | --- | --- | --- |
| WIN01 · Native Windows launcher & quickstart | `queued` | Fix `LauncherStaging` path separator assertion; verify default Windows Init (without fallback), bare direct launches, and `win-x64` quickstart (`#526`) on native Windows x64 once unified `ArtifactTools` is released. | Unblock `NB02` / `TS05` and confirm `graph_executable_smoke` passes with released helpers. |
| WIN02 · Native Windows desktop requalification | `queued` | Include `fixture_host.py` in the generated WinForms selector sources and requalify the managed desktop driver (WinForms + WPF selector, STA execution, removal controls, full edits) on native Windows x64. | Verify fresh workspace pack build and app execution without manual adaptation. |
| QUAL01 · Cross-OS native apphosts | `queued` | Investigate Linux-built native apphosts failing on macOS when running cross-OS launchers (currently only passing with apphosts disabled). | Evidence in `.cache/qualified-artifacts/re-bench-b1888b45/diag.txt`. |
| QUAL02 · Standalone runtime archive clean repeat | `queued` | Run an independent clean-repeat comparison of the whole standalone runtime archive on Debian 13 ARM64 (16 native products already verified). | Confirm archive SHA-256 parity across independent output bases. |
