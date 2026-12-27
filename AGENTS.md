# Repository guidance

Use a separate Git worktree per change.

`WORK_QUEUE.md` is the authoritative work queue: read it before starting, and update status, ownership, dependencies, worktree, and validation evidence via the lead instance. Parallelize independent slices across hosts/instances; design details only as needed. Max model: Sol 6.1 (Terra 6.1 for simpler tasks). Create one named Rex session per work item on its execution host, record host/session ID in the queue, and reuse panes instead of opening a tab per command. After review and integration, preserve evidence, remove clean completed worktrees, close that item's Rex session, and simplify/remove completed queue entries. Never discard unmerged/unrelated work, sessions, or independently managed services; pausing work does not authorize discarding it.

## Goal and current state

Sole build interface: `msbuild/defs.bzl` / `msbuild/graph.bzl` with `tools/GraphBuild` executing fresh MSBuild graphs. Bazel owns cache reuse. `ProjectSync` emits explicit graph contracts; `ArtifactTools` handles artifact extraction/composition and MTP/VSTest protocols. Baseline: Bazel 9.3.3. See `docs/api.md` and `docs/support.md` for scope/limits.

SDK toolchains consume verified archives or declared Bazel-produced artifacts; never add host-path SDK repositories. Historical commands require their recorded revisions (linked in `docs/support.md`). Only fast unit tests run automatically on PRs to main and pushes to main. Other GitHub CI requires explicit approval. Read `README.md` and `docs/support.md` before implementing changes.

## Commands

- Invoke Bazelisk directly. If it is outside PATH, use its absolute path and set `RULES_MSBUILD_BAZELISK` for scripts. CI and Linux images use 1.29.0.
- Validate tracked Starlark, shell syntax, owned .NET style/warnings, unit/tooling tests, and analysis contracts: `bazelisk test //tests/suites:repo_checks //tests/analysis:all --jobs=2 --local_test_jobs=1 --test_output=errors`
- Validate nested execution-requirement and SDK repository contracts: `bazelisk test //tests/integration:execution_requirements //tests/integration:sdk_repository --test_output=errors`
- Run graph acceptance with `bazelisk test //tests/suites:acceptance --jobs=2 --local_test_jobs=1 --test_output=errors`. See [standalone tools](CONTRIBUTING.md#standalone-tools) for Windows.
- Run .NET / Bazel: `bazelisk run //tests/suites:dotnet -- <args>` / `bazelisk <args>`
- Review changes: `git diff --check` and `git diff`

Use explicit tool overrides instead of PATH changes. Keep SDK and Bazelisk versions consistent across the tool manifest, Bazel declarations and CI. Bazel versions come from `.bazelversion` or `USE_BAZEL_VERSION`; do not add repo-managed Bazel checksums. Linux stable-path checks require the qualified Ubuntu ARM64 container (do not imply Linux x86-64 qualification from ARM64). Use fresh disposable fixture directories. Do not manually dispatch CI without an explicit request.

## Implementation direction

- Keep standard SDK-style `.csproj` files and MSBuild compilation; do not replace MSBuild with `rules_dotnet` without discussion.
- Prefer explicit project inputs, dependency edges, and configuration in `BUILD` files.
- Keep the MSBuild graph model as the only backend (no native-batch or per-project backends); keep it independent of historical per-project and discovery/replay implementations.
- Identify graph nodes by project path + global properties. MSBuild result caches hold metadata, not artifact bytes.
- Distinguish project-graph isolation from filesystem hermeticity; never claim remote-cache correctness from a warm local build.
- Account explicitly for input discovery, restore assets, generated files, stable paths, and output staging; document limitations rather than disabling isolation/sandboxing.
- Pin tools/dependencies; keep generated artifacts, downloaded SDKs, and machine-specific paths out of Git.

## Evidence and scope

Keep experiments small and independently runnable. Record command, observed result, and limits for behavioral changes in `docs/support.md` or `docs/performance.md`. Distinguish proposals from measured behavior; report blocked or unrun checks honestly.

## Documentation

- Write for current users in plain language with short, dense sections; replace stale content instead of appending logs.
- Scope by file and cross-link rather than repeating: `README.md` (value, entry points, scoped perf summary), `docs/design.md` (design), `docs/api.md` (configuration), `docs/support.md` (qualification/limits), `docs/performance.md` (measurements/reproduction).
- Keep the quick start practical with separate downloaded-SDK and source-built-SDK scenarios, explicit prerequisites and producer/toolchain boundaries, labeled non-standalone handoffs, and API-verified examples.
- Summarize evidence with scope, pins, method, results, and material limits. Separate paired timings from profiles and correctness controls. Link pinned revisions for history; keep raw reports out of Git.
- Use tables for comparisons and code blocks for commands. Cut redundant caveats, chronology, and speculation; keep decision-relevant limits.
- For docs-only changes, check local links/anchors, snippet syntax, and `git diff --check`; run builds only to validate changed instructions; do not manually dispatch CI.
