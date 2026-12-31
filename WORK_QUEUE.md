# Production readiness work queue

Authoritative work queue: update when assigning work, changing scope, finding blockers, completing checks, or integrating changes. Keep entries small until ready; remove completed entries once changes and evidence are preserved in docs/Git.

## Current status

- Bazel owns graph and Restore cache reuse. See [support and qualification](docs/support.md).
- Completed PR records (`#440`–`#531`) live in Git history and local `.cache/qualified-artifacts/`. Earlier checkpoints: [`81bfa632`](https://github.com/keegan-caruso/msbuild-bazel/blob/81bfa632/WORK_QUEUE.md), [`44268a02`](https://github.com/keegan-caruso/msbuild-bazel/blob/44268a02/WORK_QUEUE.md).

## Agreed release scope

- Linux ARM64 in the qualified [Debian 13 ARM64 worker](docs/support.md), with fresh graph actions.
- Native macOS ARM64 with ordinary actions; native Linux x64 is not a launch blocker.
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

Host addresses, service files, and client overrides stay outside Git (ignored `.cache/shared-cache/` on both Macs; user LaunchAgents require login). Linux guests require the optional host UNIX socket relay (direct guest Tailscale routing timed out). Cache retention does not replace active outputs or SDK/package acquisition.

## Active work

### Public Starlark API simplification

Tier 1 ([#529](https://github.com/keegan-caruso/msbuild-bazel/pull/529), `464aee95`) and Tier 2 ([#531](https://github.com/keegan-caruso/msbuild-bazel/pull/531), `bf9f3fed`) merged.

| Item | Status | Scope | Notes / acceptance |
| --- | --- | --- | --- |
| API03 · Phase 3: Sync, Restore, and Graph surface | `active` · lead, sync, graph · MacBook Pro · /private/tmp/msb-api03 · api03/graph · session:01a2ccc5-d58f-723a-859b-87e8bcd3b0a2 · d4757479 on bf9f3fed · Integration built, checks underway | Split `msbuild_sync` (runnable publisher) vs `msbuild_contract` (build-time JSON) and collapse `contract_only`/`package_build`/`resolve_references`/`infer_references`/`compile_membership` + retired cache kwargs into one `qualification` enum (`auto`, `none`, `restore`, `inferred`, `membership`). Collapse `share_restore` into `cache_restore` and make `msbuild_graph_restore` + `MSBuildGraphRestoreInfo` private. Retire manual `entry_projects` on `app_graph`/public `msbuild_graph` (keeping `partitions` and `msbuild_project_group`) and isolate ~22 ProjectSync codegen attrs behind a private `msbuild_graph_generated` helper. | Verify `//tests/suites:repo_checks`, `//tests/analysis:all`, `//tests/suites:fast_unit_tests`, and `//tests/integration:Integration` build; update `docs/support.md`. |

### Blocked follow-ups

| Item | Status | Scope | Blocker / acceptance |
| --- | --- | --- | --- |
| NB11 · Execution requirements | `blocked` | Keep the nested `aquery` check in `//tests/integration:execution_requirements`. | Blocked on Bazel exposing `executionInfo` to Starlark analysis tests (omitted in Bazel 9.4.0). Move assertions to analysis tests once available. |

### Open qualification follow-ups

| Item | Status | Scope | Notes / acceptance |
| --- | --- | --- | --- |
| QUAL01 · Cross-OS native apphosts | `queued` | Investigate Linux-built native apphosts failing on macOS when running cross-OS launchers (currently only passing with apphosts disabled). | Evidence in `.cache/qualified-artifacts/re-bench-b1888b45/diag.txt`. |
