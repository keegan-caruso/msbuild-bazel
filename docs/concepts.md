# Concepts

`rules_msbuild` runs fresh MSBuild graphs inside Bazel actions. Bazel owns inputs, toolchains, caching, and tests; MSBuild keeps SDK targets, evaluation, and intra-graph scheduling without spawning a process per project.

## Component ownership

| Component | Role |
| --- | --- |
| **Bazel** | Input/output graph, declared toolchains, local/remote AC/CAS caching, test runner |
| **ProjectSync** | Project evaluation, offline Restore/qualification, JSON contracts (+ optional `graph.generated.bzl`), `init` / `update` |
| **GraphBuild** | Fresh MSBuild `Build`, `Pack`, `Publish`, and `DesignTimeBuild` graphs per action |
| **ArtifactTools** | Layout extraction/composition, packaging, binary launchers, and MTP/VSTest protocol adapters |

## Contracts and synchronization

- **`msbuild_contract`** builds the JSON contract under `bazel-bin` with no checked-in generated files.
- **`msbuild_sync`** (`bazel run //:sync`) writes `graph.generated.json` and `graph.generated.bzl` (`app_graph`) into the workspace; run `bazel run //:sync -- --check` in CI to catch drift.

Qualification is automatic: plain package-free C# contracts track `.cs` membership so method-body edits rerun only the graph build, while file or `.csproj` changes rerun Sync (see [automatic qualification](reference.md#automatic-qualification)).

## Incremental compilation

- **Project groups (`msbuild_project_group`)** — Declare project ownership and direct `deps` in `BUILD.bazel`, evaluate via `msbuild_contract(group = ...)` / `groups = [...]`, and wire `msbuild_graph(..., external_projects = [...])`.
- **Partitions (`app_graph(partitions = ... | "auto")`)** — Split a synchronized graph into per-group actions under one target.

With `split_outputs = True`, each build publishes implementation DLLs, reference assemblies, and PDBs individually. Consumers compile against reference assemblies, so ABI-preserving body edits skip downstream recompilation.

## Restore caching (`cache_restore`)

On POSIX hosts, eligible locked graphs, project groups, and partitions cache offline Restore in a separate action and reuse it across qualified C# body edits. Ordinary package-free contracts, Windows builds, tool bindings, whole-graph mapped inputs, and intermediate exports restore inside Build. Leave `cache_restore` unset for platform defaults, use `False` to restore inside Build, or `True` to require a separate action. When a build-time Sync contract rejects the selected portable Restore (for example, a group exposes package paths with `GeneratePathProperty="true"`), the action fails. Set `cache_restore = False` on that graph.

Rerun Sync to refresh existing contracts. Hand-authored graph JSON must include `RestorePlan` (`ProjectOnly`, `ManagedLibraries`, or `PackageStore`), `RestoreLockedMode` (an array of project or solution paths requiring locked Restore), and `ExecutionEngine` (`InProcess` or `DesktopGraphHost`). Changing these fields invalidates cached graph actions.

## Execution modes and toolchains

- **Staged actions (default):** Inputs are staged into a private action workspace with deterministic env (`TZ=UTC`, `LANG=C.UTF-8`, `Deterministic=true`) for local/remote portability.
- **Direct local sandbox (`sandbox_inputs`):** Opt-in local POSIX mode reading eligible partitioned/grouped inputs directly inside Bazel's symlink sandbox.
- **Declared toolchains:** SDKs/runtimes come from verified downloads (`dotnet.sdk`, `dotnet.runtime`) or [private source builds](https://github.com/keegan-caruso/msbuild-bazel-source) (`dotnet_source.sdk`, `dotnet_source.runtime`); host-path SDK repos are unsupported.

See [API reference](reference.md) and [Support and limits](support.md).
