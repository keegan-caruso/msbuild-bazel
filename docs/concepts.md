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

Both accept a single `qualification` mode (`"auto"`, `"none"`, `"restore"`, `"inferred"`, or `"membership"`) controlling whether Sync runs offline Restore, qualifies compiler references, or keys `.cs` inputs on path membership alone.

## Incremental compilation

Rather than building a large solution in one action, split compilation so Bazel caches unchanged subgraphs:

- **Scoped project groups (`msbuild_project_group`)** — Declare project ownership and direct group `deps` in `BUILD.bazel`, evaluate them with `msbuild_contract(group = ":app")`, and wire `msbuild_graph(contract = ":contract", group = ":lib", split_outputs = True, external_projects = [...])`.
- **Partitions (`app_graph(partitions = ... | "auto")`)** — Keep a single `:graph` target while splitting a synchronized graph into per-group actions.

With `split_outputs = True`, each build publishes implementation DLLs, SDK reference assemblies, and portable PDBs as individual files. Consumers compile against reference assemblies and stage implementation DLLs only for runtime layouts, so method-body edits that preserve a library's reference assembly skip downstream recompilation.

## Restore caching (`cache_restore`)

By default, each uncached `msbuild_graph` runs offline Restore inside the action. Setting `cache_restore = True` splits portable offline Restore into a separate cached action on supported POSIX hosts:

- Locked graphs restore packages once with empty `.cs` placeholders so source edits reuse Restore.
- Package-free partitioned graphs share or isolate per-group `obj` trees across edits.
- Windows and projects with unsupported Restore logic fall back to in-action Restore automatically.

## Execution modes and toolchains

- **Staged actions (default):** GraphBuild stages declared inputs into a private action workspace with deterministic environment variables (`TZ=UTC`, `LANG=C.UTF-8`, `Deterministic=true`) so actions are portable across local and remote executors.
- **Direct local sandbox (`sandbox_inputs`):** Opt-in local POSIX mode that reads eligible partitioned inputs directly inside Bazel's symlink sandbox without copying.
- **Declared toolchains:** SDKs and runtimes come from verified downloads (`dotnet.sdk`, `dotnet.runtime`) or Bazel-built source producers (`source = True`). Host-path SDK repositories are not supported.

See [API reference](reference.md) for exact rule signatures and [Support and limits](support.md) for platform coverage.
