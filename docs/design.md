# Design

MSBuild builds each selected project graph in a fresh Bazel action. Bazel owns declared inputs, toolchains, action caching, and tests; MSBuild retains SDK targets, evaluation, and intra-graph scheduling without launching a process per project. There is no custom per-project cache, snapshot replay, or host-path SDK repository.

## Ownership

| Component | Runtime model | Owns |
| --- | --- | --- |
| **Bazel** | Host / remote executor | Declared inputs and toolchains, action graph, AC/CAS caching, test execution |
| **ProjectSync** | Bootstrapped against declared SDK | Project evaluation, offline Restore/qualification, generating execution contracts and optional `app_graph` wrappers, `init`/`update` |
| **GraphBuild** | Bootstrapped against declared SDK | Executing fresh MSBuild graphs (`Build`, `Pack`, `Publish`, `DesignTimeBuild`), input/reference/output verification, split publication |
| **ArtifactTools** | Native AOT helper (managed/shell fallback) | Package validation/extraction, layout and runtime composition, MTP/VSTest protocol launch, coverage mapping, graph staging/bootstrapping, contract projection, `explain`/`profile` |

`ArtifactTools` is published as a Native AOT binary for each execution platform to avoid .NET and shell overhead in layout and staging actions. [native-v0.1.1](api.md#native-aot-tools) includes separate `BuildLauncher` and `Tooling` binaries. Bazel contributor tests now check toolchain pins and versions. `ProjectSync` and `GraphBuild` must load MSBuild dynamically from the declared SDK (`AssemblyLoadContext` / `MSBuildContext.Bind`, optionally sharing SDK engine assemblies via `reuse_sdk_assemblies`).

SDKs, runtimes, NuGet archives, and task tools are declared Bazel artifacts. Compilation (`toolchain_type`) and execution (`runtime_toolchain_type`) toolchains are separate. Downloaded SDKs and runtimes resolve release metadata once per pin/platform into `MODULE.bazel.lock` facts and verify archive digests on download; downloaded and source-built layouts share `MSBuildProductInfo` identity (`runtime_identifier`, `runtime_version`, `sdk_version`, `frameworks`, and `integrity` or `source_revision`).

## Contracts and synchronization

When the BUILD file declares the source set and output paths, [`msbuild_sync(contract_only = True)`](api.md#sync) produces a JSON file for `msbuild_graph` in the same Bazel invocation. Bazel can cache this action. Any change to the declared file contents can cause synchronization to run again.

For workspaces that need ProjectSync to generate the Bazel targets too, explicit Sync publishes two revision-specific files before Bazel loads the generated macro.

- **`graph.generated.json`:** The execution contract consumed by `GraphBuild`. Nodes are keyed by workspace-relative project path + global properties. Records definition digests, declared inputs and reviewed `compileGlobs`, bound tools/trees, output ownership directories/files, target-scoped `PackOutputFiles`/`PublishDirectory` (`ForTarget`), and qualified compiler/copy boundaries.
- **`graph.generated.bzl`:** The generated `app_graph` macro wiring declared `srcs`, `project_outputs`, `project_artifacts`, `runtime_copies`, and direct project-reference metadata into Bazel rules.

NuGet resolution runs only during explicit `msbuild_nuget_update` (or `init`/`update`), writing native project locks and `nuget.lock.json` for offline Restore. With complete `srcs`, `msbuild_sync` runs evaluation, offline Restore, and private compiler qualification (or reviewed `infer_references`) inside a cacheable Bazel action (`MSBuildSyncPrepare`); a local launcher publishes or `--check`s both files. Custom MSBuild targets, task reads, and non-default outputs require reviewed `mappings.json` attestations because evaluation does not trace arbitrary file access.

### Standalone runtime graphs

The runtime repository declares the source archive, locked project files, package inventory and framework producers. The product selection in `outputs.json` gives Bazel the assembly names and paths it needs during analysis.

`RuntimeSourceProjection` uses the bootstrap SDK and locked offline Restore to evaluate the archive with its reviewed overlays. It verifies the selected producers and emits separate `src` and `eng` trees for Restore and Build, individual root files, the authored `NuGet.config`, and an inventory of configured projects and their inputs and edges.

`RuntimeGraphSync` reevaluates the projected Build closure with the same SDK, recipes and packages. It checks the inventory before running a private Build to qualify compiler references and dependency copies. Each runtime version uses one conservative group because it shares Arcade imports, custom targets and implementation dependencies. Restore and Build consume the generated contract and their own projected inputs. When an archive edit leaves those projected inputs and inventory unchanged, Bazel can reuse qualification, Restore and Build.

## Partitioning, split outputs, and invalidation

A graph builds in one Bazel action by default; a cache miss rebuilds that whole action. With [explicit or automatic partitions](api.md#explicit-partitions), each group owns a disjoint set of synchronized projects:

- **Zero-action dependency graph:** Each project gets a private metadata target numbered by sorted project path. It depends on direct references and propagates reachable edges through a transitive `depset`. Bazel detects partition cycles during analysis. One batched `MSBuildGraphContract` action projects per-partition contracts.
- **Split outputs (`split_outputs = True`):** `GraphPublication` splits owned products into individual `files/` (implementation DLL, SDK reference assembly, PDB), per-directory `extras/` trees, deduplicated `copies/` indexes (recording which copy-local DLLs/PDBs MSBuild actually emitted), `references/` metadata, and `other/`. Downstream layouts consume only the files they need; `--output_groups=+workspace` reconstructs the full tree on demand (`MSBuildGraphWorkspace`).
- **Compiler vs. runtime invalidation:** Action keys include declared inputs, global properties, SDK/runner identity, outputs, and dependency roles. Across partitions `A → B → C`, a changed `C` compiler DLL rebuilds `B`; `A` reuses compilation when `B`'s SDK-selected compiler reference bytes match and `A` does not directly read `C`. In eligible single-consumer closures with `DisableTransitiveProjectReferences=true`, producer `references/*.json` and Bazel's `unused_inputs_list` (`unused.txt`) prune private transitive DLLs from compile invalidation while keeping full implementations and symbols for runtime layouts. Task, analyzer, and tool reads remain conservative.
- **Post-build verification:** Before publishing, `GraphInputs` and `GraphVerification` verify that declared inputs were not modified, expected outputs exist, copy-local files match their declared producers, and MSBuild's resolved `ReferencePathWithRefAssemblies` matches the contract.

Each [project group](api.md#scoped-project-groups) contributes one declaration record. Sync checks project ownership, indexes duplicate assembly names by affected scope and registers a separate action for each scope. A split Build declares only its own products and checks direct external producers. Bazel expands transitive membership and external bindings from shared records when writing the selection. ArtifactTools sorts the evaluated projects and external bindings so traversal order cannot change the selected contract.

Sync tracks source membership separately from file contents. When compile placeholders are enabled, C# edits leave that list intact while additions and removals change it. Separate file sets supply the contents needed by Sync, Restore and Build. A split Build reads its own and shared C# files plus the non-C# inputs of its dependencies.

Compiler references and runtime products travel in separate transitive depsets. Compile actions receive reference assemblies and dependency metadata. Full layouts and split test launchers receive implementations, symbols and conditional copy indexes. Bazel expands staging arguments and layout entries at execution. GraphBuild combines owned products and evaluated external bindings, skips the project's own pair and records active copies. A retained layout gets an empty index if evaluation disables every external reference. A standalone project without potential copies needs no index.

At a group join, analysis checks for conflicting producers until all paths converge on a single validated producer. An explicit group source list must exactly match the selected closure, including shared files. Omitting the list lets the graph reuse the contract’s source sets directly. Only a test requesting coverage resolves its source map. Source remapping keeps local overrides and the precedence of later dependencies.

Ordinary partitions share a project-edge index. Selection follows each partition's entries and visits each incoming producer once per consumer to bind compiler and runtime files. A long chain can still require repeated work across consumers. If a consumer uses only part of a producer graph, its boundary forwards just the reachable rows. An unrelated upstream project cannot reappear in a later consumer.

The toolchain and its bootstrap runner share a single classification of the same configured SDK. Runtime-only targets use the original file set independently. SDK comparison uses the artifact set from classification. Different orderings of the same files are equivalent. A version match alone is insufficient. Source-built runtime and pack layout actions use component subsets supplied by the producer. Custom base labels without subset information still require file classification. An opaque packs tree stays an input when it supplies the ASP.NET reference pack.

## Execution and Restore modes

### Graph execution modes

| Mode | Trigger | How it runs | Trade-offs |
| --- | --- | --- | --- |
| **Ordinary staged** | Default portable path (native launcher or managed `ArtifactTools`) | Stages inputs into a disposable directory on the output volume, runs `GraphBuild action`, publishes in-process | Portable across macOS, Linux, Windows, remote cache, and RBE; copies/links inputs per action |
| **Direct Bazel sandbox** | Eligible partitions on macOS ARM64 and Linux (`SandboxBuild`, opt in via `sandbox_inputs`) | Runs `GraphBuild sandbox-action` directly with `no-remote-exec`, reading sources and boundary refs via verified sandbox links | Avoids staging copies; remote-cacheable but local-exec only; depends on local symlink sandbox |

### Restore paths

| Mode | Scope | Mechanism |
| --- | --- | --- |
| **In-action fresh Restore** | Graphs without a separate Restore action | Runs offline Restore inside the graph action (per-root, multi-root batch, or static-graph NuGet walk) |
| **Prepared whole graph** | `msbuild_graph_restore` with an explicit Restore contract | Replaces workspace and SDK roots with placeholders in Restore text files. Build verifies the manifest, expands local paths and checks package links, modes and hashes on POSIX. |
| **Package-free `share_restore`** | Plain POSIX partitions without packages | `PartitionRestore` rewrites workspace/SDK paths to portable placeholders in `project.assets.json` and `.nuget.g.{props,targets}` |
| **Locked-package `cache_restore`** | Plain POSIX C# graphs with locked packages | `PartitionRestore` emits a `managed-libraries` marker and scoped per-project `obj` + `.nuget/<id>/<ver>` trees, symlinking read-only library payloads into Build |

Prepared Restore keys include the graph contract, runner, SDK identity, declared inputs and package archives. Bazel keys the action environment and toolchain inputs. Build links package payloads into its own directory on POSIX and verifies them again after execution. These checks detect changes. Filesystem isolation depends on the Bazel execution strategy.

## Source-built SDK and runtime boundaries

Standalone CoreCLR native actions and VMR SDK builds use the [Debian 13 worker](support.md#debian-13-arm64-worker-image). The worker lock digest is a declared action input. The [worker script](../msbuild/source_native/build.sh) verifies the installed manifest, runs the build script with a clean environment and puts temporary files on the action’s scratch disk. Compiler prefix maps replace each action’s source directory with `/source` for CoreCLR or `/_/vmr` for the SDK. Bazel isolates each build. The image supplies the native toolchain. Source builds no longer download package catalogs or assemble a second root filesystem inside each workspace.

F# and NativeAOT can embed absolute source and output paths even with compiler prefix maps. The SDK action creates `/tmp/rules-msbuild-vmr` exclusively on the private, disk-backed `/tmp` mount that Bazel provides to each Linux sandbox. It fails if the directory already exists. Component actions copy only their declared predecessor trees into writable scratch. The worker script moves finished trees to the declared outputs, copies the mode manifest and reports, then removes its scratch directory. Arcade fixes archive entry order and timestamps before registering package checksums.

Pinned bootstrap SDKs remain separate from consumer toolchains. `MSBuildProductInfo` enforces version, platform, and provenance consistency across composed packs and `runtime_host` handoffs.

`ProjectSync` and `GraphBuild` currently enforce an explicit managed-SDK allowlist (`.NET`, `Web`, `Razor`, `Worker`, `BlazorWebAssembly`, `Traversal`, `NoTargets`, `IL`, `Arcade`). Non-managed native project systems (such as `.vcxproj`) are outside the managed graph contract.

See [API](api.md) for configuration and [Support and limits](support.md) for qualified platforms and boundaries.
