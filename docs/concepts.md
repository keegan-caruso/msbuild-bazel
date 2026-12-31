# Concepts

`rules_msbuild` runs standard MSBuild graphs inside fresh Bazel actions. Bazel owns declared inputs, toolchains, action caching, and test execution; MSBuild keeps SDK targets, evaluation, and intra-graph scheduling without spawning a process per project.

## Component ownership

| Component | Role |
| --- | --- |
| **Bazel** | Input/output graph, declared toolchains, local/remote AC/CAS caching, test runner |
| **ProjectSync** | Project evaluation, offline Restore/qualification, generating JSON contracts (and optional `graph.generated.bzl` macros), `init` / `update` |
| **GraphBuild** | Executing fresh MSBuild `Build`, `Pack`, `Publish`, and `DesignTimeBuild` graphs per action |
| **ArtifactTools** | Extracting/composing layouts, packaging archives, launching binaries, and adapting MTP/VSTest protocols |

## Contracts and synchronization

Every `msbuild_graph` action consumes a JSON contract describing projects, configurations, inputs, and output directories:

- **`msbuild_contract`** generates the JSON contract as a normal Bazel build action under `bazel-bin`. No generated files are checked into Git.
- **`msbuild_sync`** is a runnable target (`bazel run //:sync`) that writes `graph.generated.json` and `graph.generated.bzl` (`app_graph`) into your workspace. Use `bazel run //:sync -- --check` in CI to catch drift.

Qualification is automatic. For a plain package-free C# contract, Sync tracks which `.cs` files exist. Editing a method body reruns the graph build. Adding a source file or editing a project file also reruns Sync. See [automatic qualification](reference.md#automatic-qualification).

## Incremental compilation

Rather than building a large solution in one action, split compilation so Bazel caches unchanged subgraphs:

- **Scoped project groups (`msbuild_project_group`)** — Declare project ownership and direct group `deps` in `BUILD.bazel`, evaluate them with `msbuild_contract(group = ":app")`, and wire `msbuild_graph(contract = ":contract", group = ":lib", external_projects = [...])`.
- **Partitions (`app_graph(partitions = ... | "auto")`)** — Keep a single `:graph` target while splitting a synchronized graph into per-group actions.

With `split_outputs = True`, each build publishes implementation DLLs, SDK reference assemblies, and portable PDBs as individual files. Consumers compile against reference assemblies and stage implementation DLLs only for runtime layouts, so method-body edits that preserve a library's reference assembly skip downstream recompilation.

## Restore caching (`cache_restore`)

On supported POSIX hosts, eligible locked graphs, project groups and partitions cache offline Restore in a separate action. A package-free partitioned graph shares or isolates per-group `obj` trees. Restore can reuse a result across C# body edits when Sync has qualified source paths as Compile-only inputs.

An ordinary package-free contract restores inside Build. Windows builds, tool bindings, mapped inputs on whole graphs and intermediate exports also use in-action Restore. Even an eligible group may need to restore during Build, for example when a package reference sets `GeneratePathProperty="true"` and exposes a local package path.

Leave `cache_restore` unset to allow fallback. Set it to `False` to restore inside Build, or `True` to require a separate Restore action. Forcing it on an unsupported graph fails. For example, a package-free graph needs a group or partition plan to cache Restore separately.

## Execution modes and toolchains

- **Staged actions (default):** GraphBuild stages declared inputs into a private action workspace with deterministic environment variables (`TZ=UTC`, `LANG=C.UTF-8`, `Deterministic=true`) so actions are portable across local and remote executors.
- **Direct local sandbox (`sandbox_inputs`):** Opt-in local POSIX mode that reads eligible partitioned inputs directly inside Bazel's symlink sandbox without copying.
- **Declared toolchains:** SDKs and runtimes come from verified downloads (`dotnet.sdk`, `dotnet.runtime`) or Bazel-built source producers (`source = True`). Host-path SDK repositories are not supported.

See [API reference](reference.md) for exact rule signatures and [Support and limits](support.md) for platform coverage.
