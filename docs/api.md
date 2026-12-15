# API

Start with the [quick start](../examples/quickstart/README.md). Load rules from `@rules_msbuild//msbuild:defs.bzl`, sync from `@rules_msbuild//msbuild:sync.bzl`, and SDK declarations from `@rules_msbuild//msbuild:sdk.bzl`. See [Design](design.md) for ownership and invalidation.

## Pin, update and roll back the rules

Distribution is a pinned source revision (no published Bazel module release). In root `MODULE.bazel`, pin a reviewed full Git commit and register SDK toolchains as in the quick start:

```starlark
bazel_dep(name = "rules_msbuild", version = "0.0.0")
git_override(
    module_name = "rules_msbuild",
    remote = "https://github.com/keegan-caruso/msbuild-bazel.git",
    commit = "REPLACE_WITH_FULL_REVIEWED_COMMIT",
)
```

`0.0.0` is a placeholder, not a release/compatibility promise; the commit selects the source. Commit both the pin and `MODULE.bazel.lock`. On update: refresh/review the lockfile, run sync, review generated graph changes, and validate builds/tests. On rollback: restore the previous commit, lockfile, and matching generated declarations, then rerun checks. Keep the revision reachable via its Git remote or mirror.

API, contracts, runner, and project-cache format may change between commits (no cross-revision compatibility guarantee; Bazel action keys and project-cache fingerprints do not guarantee every revision change invalidates every entry). Until a compatibility policy exists, use separate action and project-cache namespaces/endpoints per reviewed rules revision and keep the old namespace for rollback (operational recommendation, not automatic enforcement). Keep SDK, Bazel, and package pins with each reviewed consumer state.

## SDK action inputs

The execution toolchain exposes `components.host`, `runtime`, `compiler`, `targets`, `nuget`, `packs`, `optional` and `other` as file sets. `tc.runtime` combines the host and CoreCLR. Managed tool bootstraps and shared-restore C# builds use `tc.managed`, excluding separately declared F#, NativeAOT compiler packs and templates. Shared restore also omits independently declared Roslyn `bincore` files. A whole directory artifact remains indivisible. Keep SDK targets and their symlink destinations together. General builds continue to use `tc.sdk`.

## Sync

```starlark
msbuild_sync(name = "sync", projects = ["App/App.csproj"])
```

Run `bazel run //:sync`; commit `graph.generated.json` and `graph.generated.bzl` (exposes `app_graph`). Body edits build normally; resync after project/import, package, configuration, or explicit source-list changes. `bazel run //:sync -- --check` rejects stale declarations.

`projects = ["App.sln"]` (or `.slnx`) works for update and sync: MSBuild expands the solution keeping config mappings, build exclusions, and solution-only deps; the solution is hashed/staged and derived absolute solution globals regenerate for the current workspace. One solution per target; mixed entries, `.slnf`, custom solution build hooks, and overrides of derived solution globals are unsupported.

Sync can shorten C# lists with checked, nonrecursive globs when shorter (retaining expected filenames: membership changes require sync, body edits build normally). To allow add/remove without sync, pass `mappings = "mappings.json"` with reviewed Compile-only patterns per affected configuration:

```json
{"projects":{"Library/Library.csproj":{"compileGlobs":["Library/Sources/**/*.cs"]}}}
```

Patterns are workspace-relative `directory/*.cs`, `directory/**/*.cs`, `*.cs`, or `**/*.cs`. Recursive patterns include new subdirectories and exclude `bin`, `obj`, `bazel-*`, and hidden dirs. Bazel declares current members; the contract records the pattern; sync/builds verify Compile-only selection. Membership must affect only compilation (Restore, imports, project refs stay independent). Unsupported: hidden files, symlinks, generated/bound inputs, nested Bazel packages, custom exclusions, and arbitrary owned output dirs inside recursive patterns. Files outside patterns still require sync. Root projects need an authored `NuGet.Config` and must exclude `bazel-*/**/*.cs` from MSBuild Compile items.

| Attribute | Use |
| --- | --- |
| `projects` | Project paths (`.csproj`, `.vbproj`, `.fsproj`, `.ilproj`, Traversal/NoTargets `.proj`) or one `.sln`/`.slnx` |
| `srcs` | Optional complete authored snapshot making sync preparation a cacheable Bazel action |
| `configuration`, `framework` | Default `Release`; optional entry framework |
| `inputs` | Single-file or directory-tree producer labels mapped to workspace-relative paths |
| `build_inputs` | Same bindings with bytes used only by Build; requires `preparedRestore` |
| `package_lock`, `package_locks` | Closed package inventories, including package SDKs |
| `package_build`, `package_inputs` | Offline Restore/package evaluation (defaults on with closed package inventory or complete `srcs`; extra task reads remain explicit) |
| `resolve_references` | Defaults on with `package_build`; private Build captures compiler/copy selections at supported boundaries |
| `infer_references` | Opt into [reference inference](#reference-inference) for reviewed locked graphs |
| `qualification_cache` | Auto-enabled with complete `srcs`, reference qualification, qualified execution platform, and HTTP project cache |
| `seed_build_cache` | Defaults on with eligible `qualification_cache`; consumers need matching Linux stable paths |
| `bindings` | Complete tool layouts bound to MSBuild properties |
| `mappings` | Reviewed JSON contracts for custom inputs, outputs, and dependency roles |

Assembly `Reference` items may use a `HintPath` or relative `Include` from `inputs` (sync records label/path; builds hash the DLL). Bound trees keep one producer edge and declare all member bytes as shared inputs (membership changes require resync; `inputDirectories` alone declares presence; internal symlinks and authored-path collisions fail).

`build_inputs` declares Restore needs only names/directory presence, not contents: Restore materializes empty files in the committed layout while Build hashes real producer bytes (preserving `Exists()` and globs without invalidating Restore on API edits). Membership changes require resync. Imports, explicit Restore inputs, and package-task reads cannot use `build_inputs` (use `inputs` for content/metadata reads; sync does not trace arbitrary task reads).

Unbound workspace/host assembly paths fail. Same-repo sources stage relative to that repo; cross-repo producers require `input_paths`.

Traversal/NoTargets/IL/Arcade require locking the SDK and implicit/native packages plus declaring custom tasks/products. Closed inventories enable package evaluation; unknown SDKs fail. See [qualified SDKs](support.md#qualified-sdks).

### Compiler selections

Closed sync (package inventory or complete `srcs`) runs offline Restore and Build by default in a disposable workspace, capturing SDK-selected DLLs and copy sources at supported C# reference boundaries (multi-target uses configured producer ownership). Failures, undeclared inputs, ambiguous producers, or conflicting manual bindings leave existing contracts intact. Builds consume the contract; default `--check` repeats qualification.

To reuse preparation across sync and check, declare the complete workspace:

```starlark
msbuild_sync(
    name = "sync",
    projects = ["src/App/App.csproj"],
    srcs = glob(
        ["src/**", "*.props", "*.targets", "global.json", "NuGet.Config",
         ".editorconfig", "**/.editorconfig", ".globalconfig", "**/.globalconfig"],
        exclude = ["**/bin/**", "**/obj/**"],
        allow_empty = True,
    ),
)
```

`srcs` defines everything MSBuild sees (include imports, data, locks, implicit configs; omit generated declarations and build outputs; declare cached sync and its sources in the main workspace root package; use `inputs`, `build_inputs`, and `bindings` for generated artifacts/tools; empty authored dirs cannot be represented). Bazel keys preparation on `srcs`, SDK/runner, settings, mappings, packages, and producers. The launcher accepts only `--check` (change other settings in the target). Publication protects authored files and checks both declarations before replacing either. NuGet update remains a separate resolving command.

On POSIX, Bazel runs ProjectSync directly with a parameter file listing the declared sources. ProjectSync links those files into a private directory, stages producer and package bindings when present, and writes the two declarations directly to the Bazel output tree. Restore and compiler qualification still use a writable private copy. Windows and Linux project-cache qualification keep their existing staging paths.

Closed sync reuses individual projects after source edits when `--action_env=RULES_MSBUILD_PROJECT_CACHE_URL=http://cache:8080` is set (optional `RULES_MSBUILD_PROJECT_CACHE_BEARER_TOKEN` via `--action_env`). Requires Linux with `/usr/bin/bwrap`, user namespaces, and the qualified execution image declared on the **execution** platform (SDK toolchain must also support it). Add `bazel_dep(name = "platforms", version = "1.0.0")` to `MODULE.bazel` if absent, then in root `BUILD.bazel`:

```starlark
platform(
    name = "qualified_linux",
    constraint_values = [
        "@platforms//os:linux",
        "@platforms//cpu:aarch64",
        "@rules_msbuild//msbuild:qualified_linux_bwrap",
    ],
)
```

For the qualified native Ubuntu x64 worker environment, use `@platforms//cpu:x86_64` instead of `aarch64`. Select via `--extra_execution_platforms=//:qualified_linux` (target-platform OS constraint alone does not enable it; optional capability toolchain registers automatically). Missing capability/endpoint falls back to ordinary qualification. Explicit `qualification_cache = True` forces Linux/bwrap and rejects missing inputs/endpoint; `False` disables automatic options. No endpoint is inferred from Bazel's remote cache.

Package/tool runfiles materialize before entering a fixed private namespace; authored sources are read-only; publication runs after qualification succeeds. Keys use pre-contract evaluated inputs (SDK/runner bytes, declared inputs, package archives, Restore assets, targets, conservative dep source/product hashes); hits restore verified owned artifacts and SDK compiler/copy metadata. Restore has its own verified snapshot (evaluation stays fresh; by default all source contents invalidate Restore unless exempted via root `restoreReuseInputs`). Misses run normal SDK Build; shared inputs invalidate affected keys; overlapping output owners and consumers skip reuse. Does not infer precise reference boundaries before qualification.

Eligible qualification also publishes ordinary Build snapshots to the same HTTP cache (`seed_build_cache`, defaults on with declared execution capability; disable via `seed_build_cache = False`). Consumers auto-use stable paths on that execution platform (or set `linux_stable_paths = True`) with matching SDK, runner, config, and inputs. Qualification retains intermediate outputs; the ordinary runner verifies SDK/input/output bytes, evaluated properties/items, target results, and compiler selections, reusing verified Restore products with no second compilation (incompatible handoffs fail before declaration publication). Runs only when qualification executes (whole-action hits do not refill evicted project entries). See [qualified scope](support.md#project-qualification-cache).

Complete inventories exclude unselected compiler edges from invalidation while keeping graph execution and noncompiler dep roles. New snapshots verify `ReferencePathWithRefAssemblies`; SDK and declared package/file inputs keep byte hashes. Custom task reads and Pack/Publish-specific selections still need contracts; unsupported boundaries keep conservative keys.

### Pack and Publish outputs

Rerun sync to update existing graphs. For SDK Pack, sync records the exact `.nupkg` and requested symbol archives in `PackOutputFiles` for the configurations MSBuild schedules to pack. Several projects can share a package directory. For Publish, sync records a separate `PublishDirectory` when the evaluated `PublishDir` lies outside the normal output trees. Keep the directory inside the workspace and give it a single owner. These declarations apply only to their respective target.

```starlark
app_graph(name = "package", target = "Pack")
msbuild_graph_output(
    name = "library_package",
    graph = ":package",
    path = "Library/bin/Release/Library.1.0.0.nupkg",
)
```

For custom nuspecs or target-time package naming, supply the exact archives through `outputFiles` in a Pack-specific mapping. Explicit archive mappings take precedence over inference and remain required for every action using that contract.

For a packaging action that can run after a separate Build, set `reuse_build_cache = True` on `app_graph` or `msbuild_graph`. Rerun sync to add the option to an existing generated wrapper.

```starlark
app_graph(name = "package", target = "Pack", reuse_build_cache = True)
app_graph(name = "publish", target = "Publish", reuse_build_cache = True)
```

The first phase requests normal Build results. A matching project snapshot supplies its outputs, and a miss executes the project's Build. The second phase executes the requested SDK target with `NoBuild=true` in the same staged workspace. Bazel can cache the complete packaging action. Use a fresh non-worker graph and keep the configured project references and product paths stable across both phases. The Build phase must produce all explicit `outputFiles` entries. Only the second phase requires the generated Pack or Publish products. This mode requires all Build intermediates, so it rejects contracts with replay omissions. The graph report records Build-phase reuse in `buildSeedHits` and `buildSeedMisses`.

### Mappings

Use `projectDefaults`, project-path `projects`, `frameworkOverrides`, and root `entryProperties` (graph-wide properties go in `projectDefaults.properties`). Unknown/duplicate fields, unsafe paths, and changed document attestations fail. With qualification caching, root `restoreReuseInputs` lists reviewed workspace-relative Compile files whose contents cannot affect Restore (names/modes stay keyed; definitions, explicit Restore inputs, and other files cannot be exempt; separate from `evaluationReuseInputs`).

| Contract fields | Purpose |
| --- | --- |
| `documents`, `inputItems`, `evaluationItems` | Attested target/task documents and extra reads |
| `inputDirectories`, `temporaryDirectories`, `outputFiles` | Input trees, private scratch, owned products |
| `preparedRestore`, `restoreInputs`, `restoreOutputs` | Separate Restore contract (inferred for closed standard SDK projects without package/custom hooks, or reviewed explicitly) |
| `referenceBoundary`, `implementationDependencies` | Qualified compiler boundary; conservative task/tool edges |
| `compilerReference`, `compilerReferences`, `compilerReferencesComplete` | Producer artifact, consumer selections, complete-inventory assertion |
| `dependencyCopies` | Consumer DLL/PDB/XML destinations mapped to graph/locked-package sources |
| `compileGlobs` | Reviewed C# source membership per configured project |
| `evaluationReuseInputs`, `replayOmissions` | Reviewed compiler-only inputs and disposable intermediates |

Existing workspace files named by reviewed `evaluationItems` are definition inputs for Build and prepared Restore (preserving glob membership outside the graph; scalars stay metadata).

Manual `compilerReferencesComplete: true` requires `referenceBoundary: true` and all SDK-selected project DLLs (partial maps keep conservative transitive keys). Implementation DLLs belong in `compilerReferences` when Csc reads them; extra task/tool reads belong in `implementationDependencies`.

`dependencyCopies` accepts MSBuild expressions (package sources require prepared Restore) and describes replay only (MSBuild still chooses build copies). Omitted files remain stored/verified in snapshots; required references, outputs, copies, and target-result paths cannot be omitted (qualified for Build only).

## Build and artifacts

| Rule | Use |
| --- | --- |
| `msbuild_graph_runner`, `msbuild_graph` | Runner bootstrap and graph targets (Build, Pack, Publish, DesignTimeBuild) |
| `msbuild_graph_binary`, `msbuild_graph_test` | Run/test a `project` (set `framework` if ambiguous) |
| `msbuild_graph_layout`, `msbuild_graph_output` | Export a layout, owned file, or directory tree |
| `msbuild_graph_layouts` | Merge selected configured project outputs in one action |
| `msbuild_runtime_layout` | Compose a shared framework and runtime metadata from declared producers |
| `msbuild_graph_restore` | Prepare offline Restore for a matching stable-path graph |
| `msbuild_tool`, `msbuild_file_binding`, `msbuild_native_tool` | Bind complete task/native-tool layouts |
| `msbuild_layout`, `msbuild_runtime` | Compose artifacts and describe an execution host |
| `msbuild_nuget_package`, `msbuild_generated_nuget_package` | Validate/extract acquired or produced packages |
| `msbuild_nuget_dependencies`, `msbuild_package_lock` | Declare closed package inventories |
| `msbuild_test_tool`, `msbuild_native_toolchain*` | Select package test tools and native toolchains |

Use `app_graph(name = "editor", target = "DesignTimeBuild")` to export compiler inputs for single-framework C# SDK projects. Run `bazel build //:editor` and read `bazel-bin/editor.graph/report.json`. Each entry in `projects` identifies a project by its workspace-relative path and global properties. It includes Compile items, resolved references, project references, compiler arguments, and defined constants. Resolve relative Compile paths from the staged project directory. Expand `{workspace}` to `bazel-bin/editor.graph/workspace` and `{sdk}` to the matching SDK root. Project assembly references can point to another entry's `targetPath` or `targetRefPath`; bind those to the source project. The target uses a fresh non-worker graph. For the canonical Zed / `csharp-ls` snapshot procedure, see [examples/graph-editor/README.md](../examples/graph-editor/README.md); see [graph editor snapshot qualification](support.md#graph-editor-snapshots) for measured scope and limits.

By default, Build, Pack and Publish expose their products under `bazel-bin/NAME.graph/workspace`. The default output and `MSBuildGraphInfo.directory` point directly to this tree. Custom consumers that appended `/workspace` to the provider path should drop that suffix. Keep using workspace-relative paths with `msbuild_graph_output`. The tree includes owned output directories, explicit product files, reference assemblies and the selected target's packaging outputs. Staged sources and private Restore inputs stay in scratch.

Request `--output_groups=+diagnostics` for `NAME.graph/report.json` and, with `profile_build = True`, `report.binlog`. To inspect SDK intermediate files, set `retain_intermediates = True` on the graph and request `--output_groups=+intermediates`. This preserves the remaining files from owned `IntermediateOutputPath` directories under `NAME.graph/intermediates`. Export an individual file from that tree with `msbuild_graph_output(..., intermediate = True)`. Regenerate older wrappers with `bazel run //:sync` to use the option. Product exports and layouts consume only the product tree. A change anywhere in that tree can still invalidate all its consumers.

### Configured assembly outputs

Regenerate with `bazel run //:sync` and set `app_graph(name = "graph", split_outputs = True)` for Build. The single MSBuild action declares implementation assemblies, SDK reference assemblies and separate debug symbols as individual files under `graph.graph/files/`. Optional files are absent when disabled. Each configured output directory has an `extras/` tree for its remaining files and, when needed, a copy index under `copies/`. Other owned products live under `other/`. These are the default outputs. Use `--output_groups=+workspace` or `MSBuildGraphInfo.directory` to reconstruct the complete product tree on demand.

`MSBuildGraphInfo.artifacts.projects` maps generated project/framework keys to `implementation`, optional `reference` and `symbols`, and `extras`. The provider's `artifacts` field is `None` on ordinary graphs. Split publication needs unique, non-nested output directories. Use ordinary publication for custom configurations that do not produce the declared SDK files, or for Pack, Publish and DesignTimeBuild. Compilation inside the graph still uses MSBuild's selected references.

ProjectSync derives possible copy-local files from the graph contract. The graph publishes each declared implementation or PDB once when its copies match in bytes and Unix permissions. The index records which copies the SDK actually produced and the layout actions restore them at their original destinations. Missing files stay absent. Modified copies, package assets and other unrecognized files remain in the output trees. A runtime action still declares the possible producer inputs even when a particular build omits a copy. Use a layout or directory export for a complete runtime.

Use `msbuild_graph_output` to expose an individual artifact without an extraction action. The target returns the original file at its graph path. Choose `implementation` (default), `reference` or `symbols`. Set `framework` for a multi-targeted project. A missing reference fails analysis. Use the implementation explicitly when that is the compiler's selected input, or for executable tools and analyzers.

```starlark
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_output")
load(":graph.generated.bzl", "app_graph")

app_graph(name = "graph", split_outputs = True)
msbuild_graph_output(
    name = "library_ref",
    graph = ":graph",
    project = "Library/Library.csproj",
    framework = "net11.0",
    artifact = "reference",
)
```

Use `path` when a consumer needs the stable `bazel-bin/NAME/BASENAME` location.
For an exact match in the split graph's `artifacts.files` map, Bazel creates
a symlink to the declared implementation, reference assembly or PDB. Treat
the export as read-only. For a standalone copy outside Bazel, copy the file
with links dereferenced.

Runtime directory exports still compose the selected files and copy-local
dependencies. Other paths, including individual copy-local files, use the
compatibility workspace and ownership checks. An SDK build may omit or
modify a copy, so its name alone cannot identify the producing file.

Graph and Restore targets expose their exec-configured tool in the `runner` output group (`bazel build TARGET --output_groups=+runner`).

`msbuild_native_toolchain_packages` assembles SHA-256-locked `.deb` inputs into a tool tree (using qualified Ubuntu host `dpkg-deb`). Pass a sorted `manifest` for exact file selection, or omit to retain files under `usr` and `etc` (`exclude_prefixes` supported while keeping copyright notices). `symlinks` declares post-install aliases without running package scripts; `archive = True` also emits a deterministic link-preserving USTAR tar in the `archive` output group. Missing files, dangling/escaping links, and path conflicts fail.

Batch project dirs for larger graphs (keys match generated `project_outputs`; values are layout dirs; shared destinations must have identical bytes):

```starlark
msbuild_graph_layouts(
    name = "application_layout",
    graph = ":build",
    projects = {
        "App/App.csproj|net10.0": ".",
        "Tools/Tool.csproj|net10.0": "tools",
    },
)
```

For a source-built runtime, select managed producers by the same keys and map native files to destination paths:

```starlark
msbuild_runtime_layout(
    name = "runtime_layout",
    graph = ":build",
    projects = ["CoreLib/CoreLib.csproj|net10.0", "Library/Library.csproj|net10.0"],
    native = {":coreclr": "shared/Microsoft.NETCore.App/10.0.0/libcoreclr.so"},
    version = "10.0.0",
    target_framework = "net10.0",
    target_framework_moniker = ".NETCoreApp,Version=v10.0",
    runtime_identifier = "linux-arm64",
)
```

Copies selected output dirs, writes `.deps.json`, runtime config, version, and provenance (computed contract hash), and rejects destination conflicts. `data` maps single-file labels to extra paths; `provenance` takes JSON build facts. Example omits the other assemblies/native files needed to run an app. Pass to `msbuild_runtime` or `rules_pkg`'s `pkg_tar` (see [source-runtime-app](../examples/source-runtime-app/README.md)).

Handwritten graphs pass `contract`, `srcs`, and optional `input_paths`, `bindings`, `packages`/`package_lock`; `source_root` strips a Bazel package prefix. Contracts key projects by path + global properties; `project_outputs`/`publish_outputs` map `project|framework` to `[directory, assembly_filename, output_type]`. See [attributes](../msbuild/graph.bzl).

### External project dependencies

A separate Bazel target can build a referenced C# library. Run `bazel run //:sync` and use the generated `app_graph` with `split_outputs = True` on both targets. In the quickstart, replace the single `app_graph(name = "graph")` call with the following two calls. The existing binary and test targets still use `:graph`.

```starlark
app_graph(
    name = "library",
    entry_projects = ["Library/Library.csproj"],
    split_outputs = True,
)
app_graph(
    name = "graph",
    entry_projects = ["App/App.csproj", "Tests/Tests.csproj"],
    external_projects = [":library"],
    split_outputs = True,
)
```

Each target builds its entries and their reachable dependencies, excluding projects supplied by `external_projects`. Keep the original `ProjectReference` items. MSBuild reads the external project definitions for Restore and reference resolution. Bazel gives the compiler the producer's reference assembly and supplies its implementation and symbols to runtime layouts. A body edit that preserves the reference assembly can therefore update the runtime without recompiling consumers. The diagnostics report lists `externalProjects` and counts compiler tasks.

All targets must share the synchronized contract and SDK. Two paths through a diamond may share one producer. Conflicting producers, unused dependencies and externally supplied entries fail. A library with `ProduceReferenceAssembly=false` supplies its implementation to the compiler. By default, when transitive project references are disabled, dependency resolution also needs the implementations and copy indexes of external libraries with dependencies. Edits to those implementations can rerun consumers. See the [measurements](performance.md#external-project-dependencies).

This option covers plain SDK C# Build graphs with explicit source files, a single configuration per project path, fresh Restore and standard library references. Use the whole graph for solutions, multi-targeting, packages, analyzer project references, custom reference metadata or outputs, prepared Restore, retained intermediates and build-cache reuse. ProjectSync omits the selection parameters for ineligible graph shapes. Unsupported bindings detected during analysis or execution fail the build.

### Explicit partitions

To keep one graph label while splitting compilation across Bazel actions, regenerate with `bazel run //:sync` and assign every synchronized project to one named group. In the quickstart, replace `app_graph(name = "graph")` with this call.

```starlark
app_graph(
    name = "graph",
    partitions = {
        "library": ["Library/Library.csproj"],
        "apps": ["App/App.csproj", "Tests/Tests.csproj"],
    },
)
```

Existing binaries, tests, layouts and assembly exports keep using `:graph`. To build a single group, use `bazel build //:graph__library`. The target name is the graph name, two underscores and the group name. Each group publishes split outputs and writes its own report under `NAME__GROUP.graph/` with `--output_groups=+diagnostics`. Request `--output_groups=+workspace` on `:graph` to reconstruct the full product tree. The default graph outputs point directly to each group's files.

Choose names using letters, digits, underscores and hyphens. Assign each project path exactly once, including shared libraries. The rules derive entries and cross-group edges from synchronized project references. An empty group, unknown project, or missing or duplicate owner fails during loading. Bazel reports cycles between groups during analysis and names the targets in the cycle. For example, if A references B and B references C, grouping A and C together while leaving B separate would produce a cycle.

Partitions use the [external project dependency](#external-project-dependencies) requirements and enable split outputs automatically. Omit `entry_projects` and `external_projects`. A grouping change alone needs no sync. Keeping a frequently edited branch separate can reduce its rebuild cost, while each extra group adds Restore and evaluation work. See [measured results](performance.md#explicit-partitions).

Set `share_restore = True` on a partitioned `app_graph` to run one Bazel restore action for the synchronized graph. Each original entry still runs offline NuGet restore. The action consumes the SDK, runner, contract, shared files and project definitions. Source body edits reuse its portable assets. Re-sync after changing definitions or file membership. This opt-in requires ordinary POSIX actions, default `obj` paths and plain single-configuration `Microsoft.NET.Sdk` projects with no packages, custom imports, targets, explicit Restore settings or source-dependent restore inputs. Leave it off for workers, stable paths, Windows, or a plan that stays whole.

For shared restore, sync also records the SDK-expanded project references when every project uses the same framework, default reference metadata and no documentation file. Eligible consumers load only their own projects and pass external products to SDK assembly resolution. The report exposes `ownedOnly` and `evaluatedProjects`. Older contracts and ineligible references retain SDK project evaluation.

With `DisableTransitiveProjectReferences=true`, shared restore can also keep intermediate implementations and copy indexes off a single consuming project's compile action. This requires unique assembly names, reference assemblies throughout, and external libraries whose own references are leaves. Producers publish the project assembly names used by their IL in metadata order. The SDK uses these names to include indirect runtime dependencies without exposing them to C# as direct references. A body edit preserving those edges and the public surface only refreshes the runtime layout downstream. Changing the edges or the reference DLL invalidates the consuming action. Deeper closures and mixed ownership retain SDK probing.

With the default per-group restore, a group with one entry, external dependencies and at least 32 projects in its dependency closure can use NuGet static graph Restore. This applies to plain `Microsoft.NET.Sdk` graphs without package references, extra definitions, custom targets or explicit Restore settings. Older contracts keep their previous Restore behavior. To opt out, set `RestoreUseStaticGraphEvaluation` to `"false"` in `projectDefaults.properties` and sync again. On macOS and Linux, newly synchronized plain SDK selections with multiple roots and identical global properties can share one ordinary NuGet walk. A global `RestoreUseStaticGraphEvaluation=false` permits this. Other Restore settings, custom targets, locks, unsupported paths or a long argument list keep per-root Restore.

With `profile_build = True`, the group report distinguishes `staticGraphRestore`, `batchRestore` and `restoreEntry`. It counts direct project loads under `partitionProjectLoad` and `externalProjectLoad`. The `projectEvaluation.bytes` counter measures process-wide managed allocations during graph construction. See [Restore measurements](performance.md#restore-and-evaluation-across-partitions) and [the SDK benchmark](performance.md#partition-costs-with-a-produced-sdk).

### Direct sandbox inputs

For trusted plain C# or qualified locked partitions on a local Mac, regenerate the graph and set `sandbox_inputs = True` on the partitioned `app_graph` call. Bazel runs GraphBuild directly. MSBuild reads the declared source files through Bazel's input links and writes `bin`, `obj` and NuGet state in the disposable action directory. Bazel writes each partition's selection manifest. The direct build action
validates it against the synchronized contract and publishes the selected
contract alongside the build outputs. Changes to the full contract may
invalidate all direct partitions. The runner copies generated cross-partition references to their expected paths. The report's `sandboxInputCount` counts direct source reads by path per action.

Direct sandbox actions honor `--action_env=DOTNET_PROCESSOR_COUNT=1` to
limit how many processors the .NET runtime reports to each runner and compiler.
Bazel still controls concurrent actions with `--jobs` and `--local_resources`.
This setting affects the graph action key and is visible to MSBuild tasks.
Omit it to use the runtime's normal processor detection.

Combine with `share_restore = True` for package-free graphs or `cache_restore = True` for [qualified locked graphs](#partitioning-a-locked-graph) to reuse one Restore across all groups.
For these fresh actions Bazel owns reuse. The runner reports `bazelCacheOnly = true`,
checks source digests, compiler references, declared products and copy ownership,
and skips project fingerprints and snapshot storage. Contracts with replay
omissions keep the plugin for target-result validation. Unsplit graphs, workers,
retained state and remote project caches retain their existing paths.

This experiment requires a local symlink sandbox under the default Bazel output base, a fresh Build, one project directory per top-level folder, standard `bin` and `obj` paths and a synchronized graph eligible for batched Restore or partitioned package Restore. Shared inputs are limited to `global.json` and, for locked partitions, native NuGet lock files. Use ordinary staging for custom targets, generated sources, remapped inputs, stable paths, workers, external project caches, remote execution or Windows. The option rejects unsupported layouts. An automatic plan that stays whole also needs ordinary staging.

The runner checks input links against the expected execroot paths and verifies input digests again after MSBuild. A writable target behind a symlink can still be changed by a task. Use the default staged mode if a build could write to its sources. See [benchmark and checks](performance.md#direct-reads-in-the-bazel-sandbox).

### Automatic partitions

Regenerate the graph and opt in on the Build target.

```starlark
app_graph(name = "graph", partitions = "auto")
```

ProjectSync emits the [chosen ownership](#planning-partitions) into the generated wrapper. Bazel uses the same rules, assembly boundaries, labels and aggregate outputs as [explicit partitions](#explicit-partitions). Keep consumers on `:graph`. Generated group names may disappear after a resync. Pin groups in the mappings to keep particular members together under a stable name. A dictionary passed to `partitions` replaces the plan for that target. Omitting the option keeps the original whole graph.

Automatic selection uses plain synchronized C# graphs on fresh Build. It falls back to a whole graph for unsupported inputs, other targets, retained intermediates and build-cache reuse. A small or unprofitable selectable Build stays whole with split outputs so artifact consumers still work. Do not combine automatic selection with `entry_projects` or `external_projects`. Run ProjectSync with `--check` to detect a stale plan. Source-body edits and host concurrency do not change the generated grouping.

### Planning partitions

Run ProjectSync with `--partition-report` to inspect `plan`. An ineligible graph has no plan. For an eligible graph, `groups` is either a complete ownership dictionary or null for a whole build. The report includes relative estimates of clean time, total work, critical path and expected edit work for the whole graph and chosen plan.

The optional root `partitioning` section of the sync mappings accepts these settings. The numbers below are defaults.

```json
{
  "partitioning": {
    "parallelism": 2,
    "maxPartitions": 64,
    "maxProjectsPerPartition": 64,
    "pinnedGroups": {"core": ["Library/Library.csproj"]}
  }
}
```

`parallelism` estimates concurrent actions and does not change Bazel scheduling. It and `maxPartitions` accept 1–128. A group may contain 1–4,096 projects subject to the configured size limit. Limits apply to splits. Pinned groups have exactly the listed members and take precedence over performance heuristics. Use [explicit partition](#explicit-partitions) names outside the reserved `auto_` prefix. Unknown, duplicate, cyclic or infeasible pins fail sync.

The planner walks consumers before dependencies, keeps shared projects under one owner, and packs single-consumer dependencies with their parent while preserving branches below a fan-out root. It tries the size limit and smaller caps of 32, 16 and 8. Group names derive from the owning project's path. Unpinned graphs below 32 projects stay whole. A split must improve the estimated cost of one clean build plus four edits and stay within 5% of the whole graph's estimated clean time. The [cost model](performance.md#partition-workload-and-graph-report) is a selection heuristic, not a timing guarantee.

### Profile-guided planning

To tune an automatic plan, place a versioned `profile` object inside `partitioning` in the declared sync mappings. Copy the structural `graphId` from an unprofiled `--partition-report`. For example, replace the ID and project path below with your values.

```json
{
  "partitioning": {
    "profile": {
      "version": 1,
      "graphId": "<graphId from ProjectSync>",
      "setupCost": 420,
      "externalCost": 9,
      "projects": {
        "Library/Library.csproj": {"compileCost": 125, "bodyEdits": 500, "apiEdits": 2}
      }
    }
  }
}
```

Use consistent relative units for per-action setup, per-external-project staging and project compilation. Omitted costs use the [static estimates](performance.md#partition-workload-and-graph-report). Edit frequencies are relative weights, defaulting to nine body edits and one API edit per project. All weights are integers through 1,000,000. Setup and compile costs must be positive. Staging and edit weights may be zero, with at least one edit across the graph. Unknown projects, incompatible graph IDs, unknown fields and invalid values fail sync. Regenerate the profile after a graph change. The ID covers project paths, references and artifact boundary flags. Reassess measurements when the toolchain or execution environment changes.

With a profile the planner also tries isolating up to eight unpinned, single-consumer libraries whose body edit rate exceeds twice the graph average and whose consumers can use a reference assembly. It scores each cumulative cut using the supplied costs and edit mix. Estimated clean cost must stay within 5% of the regular candidate. The report marks profiled plans and identifies a selected isolation. No timing files or local history are read during sync. See [calibration instructions](performance.md#calibrating-a-partition-profile).

### Cache locked package Restore

After [setting up a package lock](#nuget-updates), regenerate the graph with `bazel run //:sync`. For eligible graphs, opt in on the generated Build target.

```starlark
app_graph(
    name = "app",
    cache_restore = True,
    linux_stable_paths = False,
    linux_worker = False,
)
```

`bazel build //:app_restore` runs offline Restore alone. `bazel build //:app` depends on its output tree. Bazel keys Restore on the SDK, runner, synchronized contract, definitions, native locks, validated archives, other declared inputs and Compile file names. Restore sees empty files for ordinary Compile items. **Only opt in if evaluation and Restore, including package targets, never read the contents of those items.** Declare any such reads in `msbuild_sync(package_inputs = [...])` to keep those files content-keyed. Run sync after changing file membership or project definitions.

Restore caches the assets JSON, generated NuGet props and targets, and package files. Build rebinds paths in its private workspace. For plain managed libraries, Restore keeps the union of the `lib` and `ref` folders NuGet selected across all projects and target frameworks, including adjacent documentation and symbols. It omits the duplicate archives. Build links individual read-only payloads into the workspace, copies writable files and regenerates local NuGet metadata. It verifies link targets and file contents again after Build.

For locked partitions that do not use package XML documentation, pass
`--action_env=NUGET_XMLDOC_MODE=skip` to Bazel. Only the scoped Restore
action forwards this setting to NuGet. Omit it for documentation consumers.
The default retains selected XML files.

Treat the [reduced tree](performance.md#cached-package-restore) as an internal Build input. Use `@nuget//:archives` for original packages. If a project needs the whole package, set `GeneratePathProperty="true"` on its package reference and resync. An exposed package path, package build logic, analyzers, native assets or an unrecognized layout keeps the entire graph on the full private-copy path. With `profile_build = True`, inspect `operations.packageLink` and `operations.packageCopy` in the graph report for counts and logical bytes.

Build also reuses a [Bazel-cached SDK fingerprint](performance.md#sdk-fingerprint-reuse). The default runner computes it once for its declared SDK and can share it across targets using the same `runner`. Restore can run in parallel. A runner without matching SDK information falls back to hashing inside Build. With profiling enabled, `sdkHash` appears only when the graph computes the hash itself.

Sync still runs its own qualification. The graph report sets `cachedPackageRestore` when using this tree. Check the Bazel execution log for actual hits.

This option covers ordinary POSIX Build with a nonempty locked inventory, standard `Microsoft.NET.Sdk` C# projects, one configuration per project path and default `obj` asset paths. Sync omits the option for unsupported shapes such as custom Restore hooks, solutions, dynamic Compile mappings, explicit prepared Restore or tool bindings. Workers, retained intermediates, Pack and Publish use their existing paths.

#### Reference inference

For a reviewed C# project graph, set `infer_references = True` on `msbuild_sync` with complete `srcs` and a default package lock. Use `projectDefaults.referenceBoundary = true` and set `DisableTransitiveProjectReferences` to `"true"` in the mapped properties. Compare a full Sync followed by an inferred Sync with `--check` before switching. Keep the normal Build in validation. Inference skips compilation and cannot diagnose C# errors.

For a single entry project, you can also set
`projectDefaults.properties.RestoreUseStaticGraphEvaluation` to the string
`"true"` in the sync mappings. This passes the same global property to NuGet
during Sync and cached Restore. Keep this choice in the mapping for both full
and inferred qualification. The optimization requires declared sources, a
locked package build and reference resolution. Project-authored Restore
overrides and multiple entry points remain outside this opt-in.

In this mode `.cs` paths in `srcs` must be plain Compile inputs. Sync sees names and empty placeholders for globbing. Build gets the real files. Editing C# content reuses Sync, while adding or removing files changes its key. Use full qualification if evaluation, Restore or other items depend on source contents. The inferred path rejects authored property functions and C# files used as resources.

This mode uses the evaluated SDK reference assembly paths for direct references and the SDK's `ResolveLockFileCopyLocalFiles` target for entry package copies. It assumes all reachable libraries contribute standard DLL and PDB runtime copies. The runner still checks compiler inputs against actual Build results. Use full qualification for custom targets, nonstandard references, extra imports, multi-targeting, qualification caches or packages with build logic. Unsupported shapes fail with a diagnostic. See the [measured scope](performance.md#sync-without-compilation).

#### Partitioning a locked graph

For a reviewed single-framework library graph, set `projectDefaults.referenceBoundary` to `true` in the sync mappings, keep compiler reference qualification enabled, and resync. Use `app_graph(name = "app", cache_restore = True, partitions = "auto")` or supply an [explicit plan](#explicit-partitions). All groups share `:app_restore`. Resync to give each group only its own project `obj` trees and the package trees NuGet resolved for those projects, including transitive packages. Leave `share_restore` for package-free graphs. Without a supported automatic plan the graph stays whole.

Use this opt-in only for standard managed references with default project metadata, matching target frameworks and no XML documentation outputs. All packages must qualify for the reduced library layout. If Restore detects a package requiring the full tree, remove the partition plan. The runner checks the actual compiler inputs and assembles runtime copies from their producing targets. For trusted local builds, resync and add `sandbox_inputs = True` to run the partition directly inside [Bazel’s sandbox](#direct-sandbox-inputs). See the [locked graph benchmark](performance.md#locked-graph-partitions).

### NuGet updates

```starlark
load("@rules_msbuild//msbuild:sync.bzl", "msbuild_nuget_update")
msbuild_nuget_update(name = "update_packages", projects = ["App/App.csproj"])
```

Run `bazel run //:update_packages` after package, framework, central-version, or SDK changes. Resolves in a disposable copy using the declared SDK and root `NuGet.Config` hierarchy. Restore and graph evaluation isolate [user-profile settings](https://learn.microsoft.com/en-us/nuget/consume-packages/configuring-nuget-behavior), including Windows roaming/local application data. Writes native project locks (`packages.PROJECT.lock.json` with spaces→underscores in shared dirs, `packages.lock.json` otherwise; existing project-specific locks win; name collisions fail) and `nuget.lock.json` (failures leave existing locks intact). Commit both. `--check` re-resolves online and rejects stale locks.

HTTP responses cache in `<user-data>/rules-msbuild/nuget-http` (override via `-- --http-cache /abs/path`, disable via `-- --no-http-cache`). `-- --distdir /abs/archives` exports verified archives for Bazel `--distdir` (existing files must match hashes).

After first update, wire the inventory in `MODULE.bazel`:

```starlark
nuget = use_extension("@rules_msbuild//msbuild:nuget.bzl", "nuget")
nuget.lock(name = "nuget", lockfile = "//:nuget.lock.json")
use_repo(nuget, "nuget")
```

Set `msbuild_sync(..., package_lock = "@nuget//:packages")` and run `bazel run //:sync`. Bazel fetches committed archives with SHA256 verification (`@nuget//:archives` exposes `.nupkg` files). Builds/sync restore offline; native locks preserve per-framework selections and are declared build/Restore inputs. `archiveSha512` hashes whole archives (NuGet's `contentHash` may differ for signed packages and stays untouched).

Bzlmod uses Bazel's `http_file` for each locked archive. Graph builds consume the archives and one [validation receipt](performance.md#locked-nuget-inputs) per nonempty inventory. A single action checks both archive hashes, NuGet identity, ZIP readability and entry paths. Changing a package revalidates the whole inventory. With one default Bzlmod inventory and `package_build = True`, Sync uses the same validated archives for its disposable offline Restore. Additional inventories, evaluation without Restore, tools that require package directories and direct builds of `@nuget//:packages` still extract NuGet layouts with metadata.

To consume raw files from a trusted package, replace the registration above with one that maps repository names to locked IDs and versions.

```starlark
nuget = use_extension("@rules_msbuild//msbuild:nuget.bzl", "nuget")
nuget.lock(
    name = "nuget",
    lockfile = "//:nuget.lock.json",
    extract = {"iced_assets": "Iced/1.17.0"},
)
use_repo(nuget, "nuget", "iced_assets")
```

Request `@iced_assets//:files` or a file such as `@iced_assets//:package/lib/netstandard2.0/Iced.dll`. Bazel's `http_archive` expands this ZIP on demand using the same SHA-256 and repository cache key as the archive. This raw view preserves ZIP paths and skips NuGet validation and metadata generation. Restore continues to use the locked archives.

Requirements/limits: unambiguous root config, public HTTP(S) V3 feeds, no source symlinks. NuGet applies nested configs, inheritance, disabled sources, and source mappings; used configs are hashed (`--check` detects config-only changes); configs outside copied workspace/private home fail. Unqualified: custom lock locations, authenticated feeds, workloads, other native package flows. Arbitrary task reads still need contracts. Each update resolves one config (pass matching `configuration`, `framework`, `mappings` to update and sync; uses `projectDefaults.properties`/`entryProperties`; Restore keeps all authored frameworks; conflicting shared-project locks fail—use separate workspaces). Traversal, NoTargets, IL (including pinned ILAsm/ILDasm), and Arcade SDKs resolve before Restore from `global.json` `msbuild-sdks` or inline SDK versions (only used SDK archives enter the inventory; commit coordinator locks; skipped projects or unresolved SDKs fail atomically; other package SDKs unqualified). For new workspaces, run update before declaring the extension or loading generated graphs.

Handwritten inventories remain available (`allow_multiple_versions = True` allows distinct versions). For Pack, export `.nupkg` and consume via `msbuild_generated_nuget_package`.

Root/nested `.editorconfig` and `.globalconfig` files discovered by the SDK are explicit compiler inputs (auto-discovery stops at workspace root; outside reads fail; byte edits need no sync).

Task/analyzer layouts must include dependencies/data:

```starlark
msbuild_graph_layout(name = "tasks_layout", graph = ":tasks_graph", project = "Tasks/Tasks.csproj")
msbuild_tool(name = "task", layout = ":tasks_layout", entry_point = "Tasks.dll")
msbuild_file_binding(name = "binding", tool = ":task", property_name = "TaskLocation")
```

Pass bindings to sync and the generated graph (content edits invalidate consumers; property/entry-point changes require sync). Use `msbuild_graph_output(directory = True)` + `input_paths` for produced trees (consumed files still need contract inputs). Prepared Restore exports use `Restore.Outputs` ownership. Exports reject links.

## SDKs

`dotnet.sdk` selects an exact `version` or resolves from `global_json`:

```starlark
dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
dotnet.sdk(name = "dotnet", global_json = "//:global.json")
use_repo(dotnet, "dotnet")
register_toolchains("@dotnet//:all")
```

First resolution reads Microsoft release metadata and records archive URLs, SHA-512s, and bundled runtime in `MODULE.bazel.lock` (commit it). Later resolutions reuse lockfile facts (even after extension changes) and verify hashes; missing SDK/platform needs metadata access. No SDK allowlist or separate updater.

`global_json` supports case-insensitive `disable`, `patch` (default; prefers requested, else highest eligible patch in band), `latestPatch`, and `latestFeature` (highest band/patch in same major/minor), plus `allowPrerelease` (explicit preview implies prerelease). Uses published release metadata (not installed SDKs) locked in `sdk-policy-v1` facts (new metadata does not advance committed selections). Other policies and machine-local search paths fail.

After changing a pin: run `bazel run //:update_packages` (if package-backed), then `bazel run //:sync`, and commit `global.json`, package locks, `MODULE.bazel.lock`, and generated graph. Enforce locks in CI with `--lockfile_mode=error`. After switching Bazel versions, run once in update mode for registry entries (SDK facts survive; `--lockfile_mode=off` discards reuse; `refresh` keeps SDK facts). To refresh a roll-forward selection:

```sh
bazel run @dotnet//:update -- --nuget-update //:update_packages --sync //:sync
```

Updates the named root-module policy, keeping existing hashes and unrelated pins intact (declarations sharing a policy update together). Stops on failure (package failure leaves native locks/graph intact, though SDK selection may have advanced). Omit `--nuget-update` without packages, omit `--sync` to skip graph regen, or pass `--bazel /path/to/bazel` (else `RULES_MSBUILD_BAZEL` or `bazel`). Exact/disabled pins require editing their authored version.

`platforms` defaults to Linux/macOS ARM64/x64. Windows is opt-in with `platforms = ["win-x64"]` or `["win-arm64"]`; metadata resolution selects the verified ZIP archive and declares `dotnet.exe`. Native Windows execution has a separate bootstrap and isolation qualification gate; see [support limits](support.md). Optional `metadata_urls` sets `releases.json` mirrors (changing creates a separate resolution). See [qualified SDKs](support.md#qualified-sdks).

Private archives: `dotnet.sdk_archive(name, version, runtime_version, platform, urls, integrity, type = "")` + `register_toolchains("@name//:all")` (`integrity` mandatory; optional `type = "tar.zst"` supports zstd and suffixless URLs; archive must contain `dotnet` (`dotnet.exe` on Windows), SDK, and CoreCLR; platforms: Linux/macOS ARM64/x64 and opt-in Windows ARM64/x64). Adapters compile for the SDK's bundled framework and require C# 12, .NET 10, and MSBuild 18+ with stable `Microsoft.Build.ProjectCache` (SDK 8/9 engines unsupported; acquisition alone does not qualify old SDKs/workloads).

Hash-verified SDK repos are reproducible: `--repo_contents_cache` reuses expanded layouts across workspaces/bases, `--repository_cache` caches archives, and Bazel 9.3 adds `--experimental_remote_repo_contents_cache` (does not enable RBE; see [qualification](support.md#declared-native-preparation)).

`msbuild_sdk` wraps a downloaded or produced layout rooted beside its declared executable. Windows uses `dotnet.exe`, including runtime host entry points. Register `<name>_registered` and `<name>_runtime_registered`; a producer needs a separate bootstrap toolchain, and host-path SDK repos are unsupported. `runtime_host` selects a declared `msbuild_runtime` (`dotnet` or `corerun`) independently of compilation (newer hosts run older targets only when `runtimeconfig` allows).

For a fixed SDK archive whose contents are independent of build configuration,
set `share_native_runtime = True` on `msbuild_sdk`. Register
`<name>_native_runtime_registered` before `<name>_runtime_registered`.
Bazel can then reuse the compiler's execution layout when both execution and
target platforms match the SDK's OS and CPU. Keep the standard registration
for cross builds. Leave sharing disabled for configuration-dependent SDKs.

For a dedicated macOS ARM64 .NET 11 console toolchain, `reuse_sdk_assemblies = True`
on `msbuild_sdk` lets ProjectSync and GraphBuild resolve MSBuild from the
declared SDK. Bazel builds smaller adapter payloads and launches them with
`dotnet exec`. The SDK must remain available at execution. The default keeps
private copies. NuGet update keeps its own copies in either mode. Qualification
covers fresh local actions with the [locked fixture](performance.md#core-sdk-inputs).
Workers, other platforms and standalone runner distribution are outside this check.

## Runtimes

App/test execution uses the SDK's bundled shared frameworks (including ASP.NET) by default. To override the execution host with an exact CoreCLR (or ASP.NET via `kind = "aspnetcore"`, default `"coreclr"`, kept separate even for same version/metadata URL):

```starlark
dotnet.runtime(name = "app_runtime", version = "10.0.12")
use_repo(dotnet, "app_runtime")
```

Set `runtime_host = "@app_runtime//:runtime"` on the app/test target (compilation SDK unchanged; app `runtimeconfig` controls compatibility/roll-forward). For Windows CoreCLR or complete ASP.NET ZIPs, select `win-x64` or `win-arm64` in `platforms`. Uses the same metadata, hash verification, `MODULE.bazel.lock` facts, `platforms`, `metadata_urls`, and `--lockfile_mode=error` flow as `dotnet.sdk` (recoverable without metadata when archives are in repository cache or locked URLs).

Private layouts: `dotnet.runtime_archive(name, version, platform, urls, integrity)`. Source-built `msbuild_runtime` targets use the same `runtime_host` handoff; other shared frameworks need a complete declared layout.

For source-runtime builds: export a reference tree via `msbuild_graph_output`, bind it via `msbuild_sync.inputs`, compose shared-framework producers with `msbuild_runtime_layout` (or existing host layout with `msbuild_layout`), and pass the resulting `msbuild_runtime` as `runtime_host` (no manual products archive/hash report; exercised by [JIT qualification](support.md#unchanged-jit-tests)).

## Tests

`test_protocol`: `executable` (default; `expected_exit_code` 0–255, default 0, CoreCLR often 100), `mtp` (direct execution, no separate runner), or `vstest` (declared `test_runner`/`test_adapters` from locked packages; requires dotnet host). Implementation dep changes invalidate tests via their complete runtime layout even when the test DLL is unchanged.

Supports `data_paths`, `env`, `test_working_directory`, `test_output_dirs`, `test_settings`/`test_settings_output`, and `--test_filter` (MTP supports `test_filter_argument`). Empty selections fail unless `allow_empty_tests` is set. MTP/VSTest collect TRX and emit Bazel XML; failures, crashes, timeouts, and missing/malformed results fail. Sharding unsupported. See [test attributes](../msbuild/private/test_options.bzl).

For read-only POSIX apps and executable tests, set `native_runfiles = True` on
`msbuild_graph_binary` or `msbuild_graph_test` with a split Build graph, a
framework-dependent DLL, `UseAppHost=false`, and a dotnet host without custom
environment. Bazel links dependencies and `data_paths` beside the entry DLL.
The app runs there and must keep writes outside its runtime. With a registered
SDK runtime, the launcher resolves the declared dotnet executable and its
host and shared framework runfiles directly. Explicit directory exports,
custom runtime layouts and test adapters still use their declared trees. Test restrictions
match direct smoke below except that data paths are supported. Leave this off
for Windows, dynamic copy-local selection, additional SDK output files, MTP,
VSTest or writable layouts. Unexpected extra files or a partial copy index
fail the build to prevent incomplete or stale probing.

Binaries and executable tests run their selected runtime directly (staging app + data in a private writable dir by default); MTP/VSTest use a managed adapter. For read-only executable smoke tests, `direct_executable_smoke = True` on `msbuild_graph_test` runs the DLL in place (args/exit pass through; must run from Bazel test working dir without a writable copy beside the DLL; requires `executable`, exit 0, dotnet host, and no custom host env, settings, adapters, data paths, custom test dirs, filtering, or sharding).

For MTP and VSTest tests, set Bazel's `shard_count` on `msbuild_graph_test`. Each shard discovers the filtered suite, deterministically selects a subset and executes only that subset. MTP requires version **2.3 or later**, structured JSON discovery and framework support for UID filters; it partitions stable display names, keeping duplicate names together. VSTest partitions fully qualified names case-insensitively, keeping parameterized cases with the same name together. Test identities must remain stable across processes. If a VSTest filter resolves no identities during discovery (for example, a runtime-only data-row display name), shard 0 runs the original filter once and other shards return empty results. This preserves filtering and the ordinary zero-test policy while giving up parallelism for that run. Empty partitions succeed; an empty discovered suite still follows `allow_empty_tests`. Executable tests remain unsharded.

For instrumented C# coverage, set `test_coverage = "coverlet"` and run `bazel coverage //:tests --combined_report=lcov`. MTP test projects must register the declared `coverlet.MTP` package. VSTest targets must declare a `coverlet.collector` directory separately from framework adapters:

```starlark
msbuild_test_tool(
    name = "coverage_collector",
    package = "//packages:coverlet.collector",
    path = "build/netstandard2.0",
)
msbuild_graph_test(
    name = "tests",
    graph = ":graph",
    project = "Tests/Tests.csproj",
    test_protocol = "vstest",
    test_runner = ":runner",
    test_adapters = [":adapter"],
    test_coverage = "coverlet",
    test_coverage_collector = ":coverage_collector",
)
```

The referenced graph, runner, framework adapter and locked packages must already be declared; this snippet is the coverage configuration, not a standalone workspace. Qualified packages are `coverlet.MTP` **10.1.1** and `coverlet.collector` **6.0.4**. Instrumentation affects private test copies. The collector is searched in place so its bundled platform DLLs cannot overwrite the framework adapter/runtime. Ordinary `bazel test` does not enable instrumentation. Coverage exports only declared C# source mappings from graph `srcs` and individual-file `input_paths`, replacing controlled PDB workspace paths with Bazel source paths in `COVERAGE_OUTPUT_FILE`. Use graph labels when setting Bazel’s `--instrumentation_filter`. The combined LCOV report is `bazel-out/_coverage/_coverage_report.dat`. Test sharding and coverage can be used together; empty shards emit empty coverage files. Empty validated result sets may emit empty coverage; every nonempty result set requires mapped instrumented lines, including when `allow_empty_tests = True`. Coverage for F# and source-directory inputs remains unqualified.

## Restricted execution platforms

If an executor blocks local MSBuild worker pipes, declare `@rules_msbuild//msbuild:restricted_ipc` on its **execution platform**. For a local sandbox, add `bazel_dep(name = "platforms", version = "1.0.0")` to your module and put this in the root BUILD file.

```starlark
platform(
    name = "restricted",
    parents = ["@platforms//host"],
    constraint_values = ["@rules_msbuild//msbuild:restricted_ipc"],
)
```

```sh
bazel run --extra_execution_platforms=//:restricted //:sync
bazel build --extra_execution_platforms=//:restricted //:graph
```

An optional toolchain selects one MSBuild node for each Restore (`-m:1`), reference qualification and graph build on that platform. Independent Bazel actions can still run in parallel. Linux workers skip retained evaluation because it requires an out-of-process node. The restriction leaves the SDK's static graph Restore decision independent of node count.

To try the same mode without defining a platform, use `--action_env=RULES_MSBUILD_GRAPH_SINGLE_NODE=1`. Direct ProjectSync and GraphBuild invocations accept the same environment variable. Regular executors keep their existing defaults. No change to the project files or synchronized contract is required.

## Caching and workers

Bazel caches unchanged graph actions. Reusing individual project snapshots inside a changed graph requires a Linux persistent worker or HTTP project cache. Stable paths default on only on the declared qualified execution platform above (portable platforms use ordinary actions). Closed bundled `Microsoft.NET.Sdk` graphs without package tasks, custom documents, or dynamic Compile globs infer a conservative Restore contract keying all declared source bytes (`preparedRestore: false` disables globally or per project; custom Restore hooks/outputs need explicit contracts). These generated prepared Restore actions fall back to ordinary Restore on portable platforms or with `linux_stable_paths = False`. [Cached package Restore](#cache-locked-package-restore) is a separate opt-in for ordinary builds.

Snapshot replay defaults to filesystem clones with verified private-copy fallback (`RULES_MSBUILD_GRAPH_COPY_MODE=copy` forces copies for diagnosis; read before MSBuild evaluation).

On native Windows x64 or ARM64 with a matching native SDK, `app_graph(name = "graph", windows_isolation = True)` selects AppContainer isolation for that graph build. Regenerate older wrappers with `bazel run //:sync` to expose the option. It requires local NTFS control storage and uses one MSBuild node with private SDK, runner, workspace and scratch copies. Prepared Restore and external or retained project caches are unsupported. The option isolates the MSBuild graph build. Sync and application/test execution use their separate launchers. See the [native controls and limits](support.md#windows-graph-filesystem-isolation).

To isolate sync evaluation too, set `windows_isolation = True` on `msbuild_sync` and list the complete authored workspace in `srcs`. Bazel stages those files, declared bindings and the SDK in a private AppContainer. A successful run publishes the two generated graph declarations. The Windows sync action uses fresh local qualification. Native x64 `python tests/graph_build/windows_sync.py` qualified a two-project build, a generated-file check and a denied undeclared file read. Both published files retained their original contents after the denial. Native ARM64 qualification is limited to the positive C# SDK build/sync and normal-cleanup smoke described in the support document; ARM64 denial and failure/recovery controls remain unqualified.

`linux_worker = None` (default on `msbuild_graph` and newly generated `app_graph`) enables workers only for `target = "Build"` with stable paths on the declared qualified Ubuntu ARM64 or x64 execution platform (target-platform marker alone does not enable it; Restore, Pack, Publish, and portable runs stay ordinary). `linux_worker = False` or `linux_stable_paths = False` opts out; explicit `linux_worker = True` works with stable paths including reviewed Publish. Bazel selects worker strategy automatically; `--worker_sandboxing` enables the outer worker sandbox. On Bazel 9.3.3, add `--experimental_worker_cancellation` to request cooperative JSON cancellation of sandboxed workers. Older wrappers with explicit `linux_worker = False` keep that opt-out until resynced. See [worker qualification](support.md#linux-worker-qualification) and [limits](support.md#limits).

On native macOS ARM64 with an APFS output volume, `app_graph(name = "graph", macos_worker = True)` selects a persistent graph broker for ordinary Build actions. Regenerate older wrappers with `bazel run //:sync`. Use `--worker_sandboxing` and add `--experimental_worker_cancellation` for cooperative cancellation. Each request restores and builds in a fresh filesystem sandbox with one MSBuild node. The SDK and runner are read-only. Publication uses private APFS copies. Prepared Restore, retained project/evaluation caches and external cache endpoints are outside this mode. See the [macOS worker scope](support.md#macos-worker-qualification).

Bazel queues requests and runs one request per graph worker. Partitions with the same runner, SDK, sandbox, startup options and environment can share a pool. Separately generated targets create their own runners by default. Regenerate older wrappers with `bazel run //:sync` to share a runner explicitly.

```starlark
app_graph(name = "graph")
app_graph(name = "profiled", runner = ":graph_runner", profile_build = True)
```

Use `--worker_max_instances=MSBuildGraph=1` to allow one broker **per worker key**. Different runners or `worker_cache_mb` values use separate keys. For local scheduling Bazel reserves 4 CPUs and 4096 MB per ordinary Linux worker action, or 1 CPU and 1024 MB for macOS and restricted single-node workers. Tune the host budget with `--local_resources=cpu=4 --local_resources=memory=6144`. These estimates govern concurrent actions. They do not limit process RSS or idle workers.

Retention budgets (not peak RSS caps): `worker_cache_mb` defaults to 4096 logical MiB; `evaluation_cache_mb` defaults to 512 MiB (`0` disables). Profiling is off by default. Reviewed `evaluationReuseInputs` (paths or `@(Compile)`, which with Compile globs also reviews future members) retain evaluation with prepared Restore and stable workers; other input/config/membership changes and failures reset it. Byte verification stays fresh; arbitrary evaluation-time external/process reads cannot be safely retained. Opt in per project via sync mappings after verifying contents cannot affect evaluation (property functions, custom evaluation-time reads):

```json
{"projects":{"App/App.csproj":{"preparedRestore":true,"evaluationReuseInputs":["Program.cs"]}}}
```

Enable both cache layers against a trusted HTTP AC/CAS service (optional `RULES_MSBUILD_PROJECT_CACHE_BEARER_TOKEN`):

```sh
bazel build //:graph --remote_cache=http://cache:9090 \
  --action_env=RULES_MSBUILD_PROJECT_CACHE_URL=http://cache:9090 \
  --remote_download_outputs=all
```

Both caches have separate keys; Restore hits skip preparation; SDK/package acquisition is separate. Missing blobs rebuild; corruption fails; transfers retry/verify. Read-only independent consumer:

```sh
bazel build //:graph --remote_cache=http://cache:9090 \
  --remote_upload_local_results=false \
  --action_env=RULES_MSBUILD_PROJECT_CACHE_URL=http://cache:9090 \
  --action_env=RULES_MSBUILD_PROJECT_CACHE_READ_ONLY=1
```

`RULES_MSBUILD_PROJECT_CACHE_READ_ONLY` (`0` default, `1` read-only) fetches snapshots and builds misses locally without sending project-cache PUTs or repairing missing entries; applies to prepared sync qualification and cache seeding too (direct `ProjectSync` uses `--qualification-cache-read-only` with `--qualification-cache`). Source-runtime setup persists this mode (changing requires a fresh output).

Publication policy requires serialized publishing processes per shared endpoint/key namespace across all hosts/containers (a single host alone does not serialize processes; use separate read-only credentials where supported—the client flag is not access control). Concurrent identical writes keep complete content-addressed snapshots; serialized divergent outputs fail before replacing pointers. Ordinary Bazel HTTP AC lacks conditional-write atomicity, so racing divergent writers are unsupported (local locks or post-upload checks do not establish cross-machine atomicity). Failed uploads may leave unreferenced CAS blobs; action pointers publish only after all payloads and manifests complete.

Cache recovery is neither remote execution nor proof of filesystem hermeticity.

## Local Debug source paths and watch

`app_graph(name = "graph", debug_source_root = "/absolute/checkout")` records an explicit local source directory in Debug PDBs. Regenerate older wrappers with `bazel run //:sync`. Configure sync with `configuration = "Debug"`; every configured project must remain Debug. Compilation still reads staged declared inputs. The directory is a metadata destination, not another input root. The default remains the portable `/_/workspace` mapping.

This option supports ordinary fresh Build actions. Workers, filesystem-isolated modes, prepared Restore and other targets are rejected. Use the physical checkout path that watch evaluates (for example, `pwd -P`). The root must be absolute and cannot contain commas, equals signs, semicolons or newlines; spaces work. Both Bazel action identity and project-cache fingerprints include the mapping. Different checkout paths produce different PDBs. Coverage retains its portable-PDB workflow; combining coverage with this local debugging option is unqualified.

The [watch fixture](../tests/graph_build/watch.py) provides a reproducible two-project development handoff on native macOS ARM64:

```sh
python3 tests/graph_build/watch.py /tmp/fresh-graph-watch
bash /tmp/fresh-graph-watch/watch.sh
# In another terminal, edit source workspace/Library/Value.cs inside that directory.
# Ctrl+R in watch forces a graph rebuild and process restart; Ctrl+C stops watch.
# Alternatively, restart automatically on each edit without applying deltas:
bash /tmp/fresh-graph-watch/watch-restart.sh
```

Prerequisites are Python 3.9+, the pinned Bazelisk bootstrap, and network access for missing declared SDK archives. The fixture resolves `@dotnet//:dotnet` from its declared SDK, builds Debug outputs through the public graph, and copies its DLL/PDB/intermediate outputs into a mutable development tree. Its generated `watch.targets` disables SDK compiler execution and invokes the generated Python Bazel callback before an ordinary full build. SDK [`dotnet watch`](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-watch) supplies the managed hot-reload agent and deltas. The second script selects `--no-hot-reload`, rebuilding through the same callback and restarting after source edits. This is an explicit development handoff, not a separate compilation backend or a first-class watch rule. Keep its generated workspace and callback together; they contain local tool paths and are not source declarations to check in. See [local Debug watch qualification and limits](support.md#local-debug-watch-and-hot-reload).
