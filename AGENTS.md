# Repository guidance

Use a separate Git worktree per change.

`WORK_QUEUE.md` is the authoritative work queue: read it before starting, and update status, ownership, dependencies, worktree, and validation evidence via the lead instance. Parallelize independent slices across hosts/instances; design details only as needed. Max model: Sol 6.1 (Terra 6.1 for simpler tasks). Create one named Rex session per work item on its execution host, record host/session ID in the queue, and reuse panes instead of opening a tab per command. After review and integration, preserve evidence, remove clean completed worktrees, close that item's Rex session, and simplify/remove completed queue entries. Never discard unmerged/unrelated work, sessions, or independently managed services; pausing work does not authorize discarding it.

## Goal and current state

Sole build interface: `msbuild/defs.bzl` / `msbuild/graph.bzl` with `tools/GraphBuild` executing fresh MSBuild graphs. Bazel owns cache reuse. `ProjectSync` emits explicit graph contracts; `ArtifactTools` handles artifact extraction/composition and MTP/VSTest protocols. Baseline: Bazel 9.4.0. SDK toolchains consume verified archives or declared Bazel-produced artifacts; never add host-path SDK repositories. Only fast unit tests run automatically on PRs to `main` and pushes to `main`; do not manually dispatch other GitHub CI without an explicit request. Read `README.md` and `docs/support.md` before implementing changes.

## Commands

- Invoke Bazelisk directly (CI/Linux images use 1.31.0; if outside `PATH`, use its absolute path and set `RULES_MSBUILD_BAZELISK`).
- Repo checks and analysis: `bazelisk test //tests/suites:repo_checks //tests/analysis:all --jobs=2 --local_test_jobs=1 --test_output=errors`
- Execution-requirement and SDK contracts: `bazelisk test //tests/integration:execution_requirements //tests/integration:sdk_repository --test_output=errors`
- Graph acceptance: `bazelisk test //tests/suites:acceptance --jobs=2 --local_test_jobs=1 --test_output=errors` (see [CONTRIBUTING.md](CONTRIBUTING.md#running-tests) for Windows)
- Run .NET / review diff: `bazelisk run //tests/suites:dotnet -- <args>` / `git diff --check`

Use explicit tool overrides instead of `PATH` changes. Keep SDK and Bazelisk versions consistent across tool manifests, Bazel declarations, and CI. Bazel versions come from `.bazelversion` or `USE_BAZEL_VERSION` (no repo-managed Bazel checksums). Linux stable-path checks require the qualified Debian 13 ARM64 container (do not imply x64 qualification from ARM64). Use fresh disposable fixture directories.

## Implementation direction

- Keep standard SDK-style `.csproj` files and MSBuild compilation; do not replace MSBuild with `rules_dotnet` without discussion.
- Evaluate MSBuild project/solution/traversal graphs via the MSBuild SDK (`Microsoft.Build.Graph.ProjectGraph` and evaluation APIs) rather than hand-parsing project/solution files; likewise consume CMake/Ninja's evaluated build model rather than parsing `CMakeLists.txt`.
- Keep core Bazel rules (`msbuild/defs.bzl`, `msbuild/graph.bzl`, `msbuild/sdk.bzl`) general; quarantine VMR/source-SDK/runtime-specific allowances under `msbuild/source_sdk/`, `msbuild/source_runtime/`, and `msbuild/source_native/`.
- Prefer explicit project inputs, dependency edges, and configuration in `BUILD` files.
- Keep the MSBuild graph model as the sole backend; identify graph nodes by project path + global properties (MSBuild result caches hold metadata, not artifact bytes).
- Distinguish project-graph isolation from filesystem hermeticity; never claim remote-cache correctness from a warm local build. Document limitations rather than disabling isolation/sandboxing.
- Pin tools/dependencies; keep generated artifacts, downloaded SDKs, and machine-specific paths out of Git.

## Evidence and documentation

- Keep experiments small and independently runnable. Distinguish proposals from measured behavior; report validation commands, results, and unrun/blocked checks in PR descriptions — never append per-PR qualification records or running performance updates to docs.
- Keep docs concise and user-focused (thin `README.md`, single-purpose files in `docs/`). Scope by file and cross-link rather than repeating; use tables for comparisons and code blocks for commands; update `docs/support.md` only when platform support or major limits change.
- For docs-only changes, check local links/anchors, snippet syntax, and `git diff --check`; run builds only to validate changed instructions.
