# Production readiness work queue

This file is the authoritative work queue. Update it when assigning work, changing
scope, finding a blocker, completing checks, or integrating a change. Keep entries
small until they are ready to execute. Completed entries may be removed or reduced
to a short result after their changes and evidence are preserved.

Execution resumed at the user's request. Use the Macs for edits, builds and portable
checks. The user reports a new Azure Ubuntu 26.04 x64 Rex connection for scoped
Linux-specific qualification only; its availability has not been independently
verified. Prepare bounded checks before using it and batch them to minimize cost.
Do not launch qualification jobs until dispatched; preserve existing Linux evidence.

## Direct smoke launcher (#215)

## Agreed release scope

- Bazel 9.3.2 only initially; drop Bazel 8.x support and qualify later 9.x updates
  explicitly. Preserve historical measurement pins rather than relabeling evidence.
- Native macOS ARM64 with ordinary actions. Native Linux x64 is not a launch blocker.
  Define the exact producer, consumer, Build/test/Pack/Publish and execution
  boundaries during qualification; do not infer complete upstream parity or signing.
- Retain the graph backend, declared toolchains and explicit inputs.
- GitHub CI remains manual and requires an explicit request.

## Dispatch and completion

The coordinating instance owns queue edits; agents report results for it to record.
Use Sol 6.1 as the maximum model for medium/large work; use Terra 6.1 for simple,
bounded changes and checks. Assign non-overlapping files and a separate worktree to
each change. Create a new named Rex session for each work item on its execution
host; record the host and session ID with the assignment. Reuse panes rather than
opening a new tab for every command. Parallelize independent work across hosts and agent instances, without
requiring a complete design before starting. Track dependencies before dispatch.

Start with one heavy build per host; lightweight edits, reviews and checks may run
concurrently. Measure before increasing concurrency. Check free space before heavy work. Share the bounded cache; do not retain duplicate
persistent action caches. Keep active outputs disposable and preserve small reports.

Statuses: queued, active, blocked, review, done. A passing agent report alone is not
integration. Before marking done, review the diff, run the relevant checks, preserve
evidence and integrate the change. Then verify the worktree is clean and remove it
without force, then close that work item's Rex session. Preserve the reports before
closing its terminal output. Never delete unmerged work or unrelated worktrees,
sessions or independently managed services. Remove completed
scratch outputs only after preserving useful reports and verifying ownership.

## Host allocation

| Host | Assignment | Resource and transport notes |
| --- | --- | --- |
| MacBook Pro | Source edits, portable checks, producer builds, integration review | 18 GiB RAM; approximately 241 GiB free at setup. Primary checkout is the integration point. |
| Mac mini | Shared cache, native macOS independent consumers and portable checks | 16 GiB RAM; approximately 279 GiB free after authorized container reset, before new jobs. Cache eviction budget 50 GiB, hard cap 53 GiB. |

Host addresses, service files and client overrides stay outside Git. Both hosts have
ignored `.cache/shared-cache/` client configuration. Linux guests require the optional
host UNIX socket relay because direct guest Tailscale routing timed out. Native
cross-host Bazel 9.3.2 reuse and Linux curl transport passed; full Linux Bazel/MSBuild
recovery remains to be qualified. Cache retention does not replace active outputs or
SDK/package acquisition. User LaunchAgents require login.

## Ready and deferred work

| ID | Priority / status | Task and acceptance | Owner / host / worktree | Dependencies and evidence |
| --- | --- | --- | --- | --- |

## Completed work

Passing affected controls do not imply a passing complete release gate. Reports
retain commands, pins, worktree/session ownership and limits; task branches remain
available after clean worktree removal.

| ID | Integration / result | Evidence and limits |
| --- | --- | --- |
| Policy | Azure qualification-only host policy recorded; local documentation worktree removed and Rex session closed after integration. | MacBook; worktree `/tmp/msbuild-azure-policy`; Rex `session:01a1e0d5-4877-71fb-9624-24f47ee139fc`. `git diff --check` passed; no host verification, Linux jobs or CI. |
| Q02a | PR173 (`12ff41e`): replay fixture roots and native default NuGet HTTP-cache isolation repaired; assertions retained. | `/tmp/msbuild-q02a-evidence-1115/REPORT.md`; native macOS ARM64/SDK10.0.400/Bazel9.3.2 full owned .NET gate and all17 graph acceptance slices plus native quickstart pass. Platform-specific skips remain; no Linux qualification or CI. |
| R02-R08 | `0ff6eda` through `b8cddc1`: all seven review fixes implemented, independently reviewed and integrated across both Macs; controls/docs wired. Clean worktrees and dedicated sessions removed; branches/evidence preserved. | `/tmp/msbuild-review-fixes-1115/REPORT.md`; composed owned builds/style, scaffold and affected native controls pass. Native gate failures resolved by Q02a; actual Linux qualification remains pending. No end-to-end speedup claim or CI. |
| R01 | Static deep review of `307dca0` complete; no production edits or CI. Review worktree clean and removed; dedicated local Rex session closed. | `/tmp/msbuild-deep-review-report-1113.md`; independent `/tmp/msbuild-graph-review.md` and `/tmp/msbuild-sync-review.md`. Seven ranked recommendations, refactor boundaries and validation proposals; no benchmark or new qualification claims. |
| Q01 | `e002504`: shared HTTPS container defaults and generic guest relay. Portable controls3, fresh Linux direct quickstart test/run and existing integration controls2 passed before Linux deferral. | `/tmp/msbuild-q01-evidence-1113/REPORT.md`; prior native cross-host tiny-action recovery `/tmp/msbuild-cross-host-cache-20261113/REPORT.md`. No complete Linux cross-host graph recovery or worker claim. |
| Q02 | `c3bc5ae` (`12f1143`): supported package-SDK/protocol/payload fixture repairs and local-cache acceptance isolation. Affected native9.3.2 controls pass; full gate passed9 slices then stopped at Q02a. | `/tmp/msbuild-q02-evidence-1113/REPORT.md`; mini `/Users/keegancaruso/q02-evidence-1113`. Mini equivalent commit `992e58b` retained after all4 file hashes matched. Native tools preserved at mini `~/.cache/msbuild-native-tools-1113`, SDK10.0.400 verified. No nested integration or complete acceptance pass. |
| Q03 | `4d23b2a` (`15e5ae2`, `25857f4`): explicit override then repository pin, recorded/resume-validated workflow selection, active9.3.2-only baseline. Native analysis25, scaffold, portable tooling and owned builds/format pass. | `/tmp/msbuild-q03-evidence-1113/REPORT.md`. Historical Q02a native fixture failure is resolved; Linux qualification remains pending. |
| Q07 | `5e93290` (`9591cbe`): private graph selection/path helpers preserve rule-specific actions/errors. Native analysis31/31, scaffold, buildifier and diff checks pass. | `/tmp/msbuild-q07-analysis-rerun-1113.log`, `/tmp/msbuild-q07-check-1113.log`. No Linux or CI. |

## Later work

| ID | Priority / status | Next decision or acceptance boundary |
| --- | --- | --- |
| Q08 | P1 / queued | Versioned distribution, consumer install/upgrade/rollback, API and cache compatibility policy. Choose packaging when release gate is stable. |
| Q10 | P1 / queued | Sustained representative application and source-build trials; record peak memory, disk growth, correctness and tail latency before setting production budgets. |
| Q11 | P1 / queued | Move the project to .NET 11: select and pin the SDK/runtime release, migrate owned target frameworks and verify MSBuild API compatibility; keep bootstrap, toolchain/catalog defaults, tests and current documentation consistent. Qualify supported platforms and preserve historical measurement pins. Migration is separate from the current review fixes; release availability/selection remains to be decided. |

## Completed setup

- Mac mini Apple containers, images and volumes reset directly by coordinator with
  user authorization; free space rose from 72 to 279 GiB. Host files were preserved.
- Native shared cache provisioned with private Tailscale HTTPS, zstd and bounded
  storage. Both hosts have private UNIX socket relays for guest transport.
- Tiny Bazel action recovered across hosts on 9.3.2 with a fresh consumer output
  base, uploads disabled and matching output digest. Namespaced project HTTP probes
  passed. This is transport evidence, not full graph qualification.
