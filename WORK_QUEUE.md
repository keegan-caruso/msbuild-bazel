# Production readiness work queue

Authoritative work queue. See [AGENTS.md](AGENTS.md) for dispatch, worktree, Rex session, and completion rules, and [docs/support.md](docs/support.md) for current platform support. Completed PR records live in Git history and local `.cache/qualified-artifacts/`.

## Scope and budgets

- Baseline: pinned [`.bazelversion`](.bazelversion) and [`global.json`](global.json); MSBuild graph backend, declared toolchains, and explicit inputs only.
- Gates: Debian 13 ARM64 worker with fresh graph actions + native macOS ARM64; native Linux x64 is not a launch blocker.
- Budgets: one heavy build per host; default container 4 CPUs / 6 GiB, 2 Bazel jobs, 1 local test; check free disk before heavy work. Statuses: `queued`, `active`, `blocked`, `review`, `done`.

| Host | Role | Notes |
| --- | --- | --- |
| MacBook Pro | Edits, portable checks, producer builds, integration | 18 GiB RAM; primary checkout is integration point |
| Mac mini | Shared cache, macOS consumers, portable checks | 16 GiB RAM; Tailscale HTTPS zstd cache (50 GiB eviction / 53 GiB cap; Linux guests need host UNIX relay) |
| Azure VM | Linux/Windows qualification (deallocated) | 256 GiB `/build`; re-enable only with user approval, run bounded jobs, copy reports to Mac, deallocate immediately |

## Active work

### Source SDK build performance and remote execution

North star: edit one runtime source file and remotely recompile only affected native objects, relink affected libraries, reassemble the SDK, and rerun only affected tests from cache. Keep core rules general; quarantine VMR orchestration under `msbuild/source_sdk/`, `msbuild/source_runtime/`, and `msbuild/source_native/`.

| Item | Status | Depends on | Next / acceptance |
| --- | --- | --- | --- |
| RBE04 · Decouple native runtime and SDK reassembly | `queued` | — | #565/#567 merged ARM64 host/JIT/VM checks. Verify host, JIT, and VM execution on x64, and edited VMR installer parity (including four static consumers) on both RIDs. Evidence: `.cache/qualified-artifacts/rbe04-e804d57b/RESULTS.md`. |
| RBE04b · Granular runtime runfiles and test invalidation | `queued` | RBE04 | #566/#568 merged ARM64 selective reruns and single-host RBE (116/116 cache hits). Verify x64 and cross-host recovery; consider separate DWARF files. Evidence: `.cache/qualified-artifacts/rbe04b-e804d57b/RESULTS.md`. |
| RBE05 · Avoid unnecessary rebuilds after managed edits | `queued` | — | #564/#559 merged ASP.NET Core and WindowsDesktop isolation (Roslyn still consumes WPF/WinForms on Linux). Full desktop edit timing and installed SDK parity pending. Evidence: `.cache/qualified-artifacts/rbe05-e804d57b/`. |
| RBE06 · Native compilation by translation unit | `queued` | RBE04 | #567 merged x64/ARM64 JIT & CoreCLR object loops and x64 System.Native parity. Verify x64 runtime reassembly, affected tests, and remote object execution. Evidence: `.cache/qualified-artifacts/rbe06-e804d57b/RESULTS.md`. |
| RBE07 · Measure scaling and recovery | `queued` | RBE04b, RBE06 | #568 merged 1-vs-2 slot ARM64 VM scaling. Investigate 8 clean include-path warnings, warm-content crossover, cross-host and x64 scaling (4–8 workers pending capacity). Evidence: `.cache/qualified-artifacts/rbe07-e804d57b/`. |

### Follow-ups and blocked items

| Item | Status | Scope / acceptance |
| --- | --- | --- |
| WIN02a · Windows managed test bootstrap | `queued` | Resolve MSB3231 removing loaded `Microsoft.Testing.Platform.MSBuild.dll`; verify `bazelisk test //tests/suites:managed_NuGetUpdate` on Windows x64 (`.cache/qualified-artifacts/qualification-d636fa05/win02-desktop/job13.log`). |
| NB11 · Execution requirements | `blocked` | Move `aquery` check in `//tests/integration:execution_requirements` to Starlark analysis tests once Bazel exposes `executionInfo` (omitted in 9.4.0). |
| RBE04a · Separate SDK production and consumption | `deferred` | #559 added pinned consumers and distribution staging. Defer CI publication and default adoption (not required for incremental/RBE work). |
