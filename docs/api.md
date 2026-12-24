# API

Start with the [quick start](../examples/quickstart/README.md). Load rules from `@rules_msbuild//msbuild:defs.bzl`, sync from `@rules_msbuild//msbuild:sync.bzl`, and SDK declarations from `@rules_msbuild//msbuild:sdk.bzl`. See [Design](design.md) for ownership and invalidation.

## Pin, update and roll back the rules

Use [v0.1.0](https://github.com/keegan-caruso/msbuild-bazel/releases/tag/v0.1.0) with Bazel 9.3.3. Download `rules_msbuild-0.1.0-bcr.tar.gz` from the release, review the pinned source integrity in `source.json`, and extract the registry into an empty directory. Use both registries until the module is available in the Bazel Central Registry.

```sh
bazel build --registry=file:///absolute/path/to/registry --registry=https://bcr.bazel.build //:app
```

To apply these flags across commands, put both flags on a `common` line in your local `.bazelrc`. In the [quick start](../examples/quickstart/README.md), remove `local_path_override` and use the following dependency. Keep the SDK registration.

```starlark
bazel_dep(name = "rules_msbuild", version = "0.1.0")
```

For a reviewed development revision, add this override.

```starlark
git_override(
    module_name = "rules_msbuild",
    remote = "https://github.com/keegan-caruso/msbuild-bazel.git",
    commit = "REPLACE_WITH_FULL_REVIEWED_COMMIT",
)
```

With a Git override, the commit selects the source. Commit both the pin and `MODULE.bazel.lock`. On update: refresh/review the lockfile, run sync, review generated graph changes, and validate builds/tests. On rollback: restore the previous commit, lockfile, and matching generated declarations, then rerun checks. Keep the revision reachable via its Git remote or mirror.

During 0.x, patch releases retain public rule signatures. Minor versions may change them. We document deprecations and migrations in release notes before removing supported options, except for urgent correctness or security fixes. Generated contracts and runner protocols are revision-specific. Treat each rules version, SDK or execution image change as a new cache epoch. Keep separate remote cache namespaces when rolling forward and back. Never mix generated files or runner binaries across revisions.

## Native AOT tools

With the standard SDK registration, Bazel selects [native-v0.1.1](https://github.com/keegan-caruso/msbuild-bazel/releases/tag/native-v0.1.1) by **execution** OS and CPU on macOS ARM64, glibc Linux ARM64/x64 and Windows x64. Only the selected archive is needed. [SHA-256 pins](../msbuild/native_tools.bzl) protect each download. A failed download or checksum stops the build. Root-module registrations take precedence.

Other platforms retain the managed and shell paths. On Linux, Bazel's OS and CPU constraints do not distinguish musl or older glibc from the tested Ubuntu hosts. To disable the release bindings, including on incompatible Linux workers, put `build --@rules_msbuild//msbuild:native_helpers=false` in the consumer's `.bazelrc`. This leaves explicitly registered toolchains available.

To build your own executables, publish once per execution OS and CPU from the same rules revision. The producer needs the pinned SDK, access to the Native AOT packages and a native linker. Run from the rules checkout and choose a new directory.

```bash
bash scripts/publish-native-tools.sh .cache/native
RULES_MSBUILD_NATIVE_TOOLING="$PWD/.cache/native/Tooling" bash scripts/check.sh
```

The directory contains three executables and `SHA256SUMS`. On Windows use the `.exe` filenames. Tooling takes the rules checkout as its first argument and can run directly, for example `.cache/native/Tooling "$PWD" check --toolchain-only`. It still uses the configured Bazel and lint tools.

For a local consumer, copy ArtifactTools and BuildLauncher into a disposable workspace's `native/` directory, preserving executable permissions. Add this `native/BUILD.bazel` for an Apple Silicon execution host.

```starlark
load("@rules_msbuild//msbuild:native_tools.bzl", "msbuild_native_tools")

msbuild_native_tools(
    name = "tools",
    runtime_identifier = "osx-arm64",
    artifact_tools = "ArtifactTools",
    build_launcher = "BuildLauncher",
)
```

Add `register_toolchains("//native:tools")` to the consumer's `MODULE.bazel` alongside the SDK registration. For shared builds, store each executable in an artifact repository and use SHA-256-pinned `http_file` labels with `executable = True`. Register a separate toolchain for each execution platform. Unmatched platforms keep the managed and shell implementations.

ArtifactTools runs package, extraction and layout actions directly. BuildLauncher stages files, assembles runtime trees and invokes the declared SDK for bootstrap and ordinary graph actions. GraphBuild and ProjectSync still load MSBuild from that SDK. When a native Windows toolchain matches both the target and execution OS and CPU, Bazel copies the native executables unchanged and supplies launch requests through runfiles. Use `bazel run` for Sync, NuGet updates and applications, and `bazel test` for executable, MTP and VSTest tests. These targets require Bazel's launch environment. Republish both tools at the pinned revision when upgrading. Linux stable paths and unmatched target launchers retain their existing shell implementations. See [qualification](support.md#native-aot-tools).

## Pinned native tool archives

Publish from a reviewed checkout on each execution platform. Use a new directory. The first command builds locally and prints the archive SHA-256. The optional second argument uploads the archive and its checksum to an existing GitHub release using the authenticated GitHub CLI. It does not replace existing assets.

```bash
bash scripts/release-native-tools.sh .cache/host-release
# For a release maintainer with an existing tag and release
bash scripts/release-native-tools.sh .cache/upload "$RELEASE_TAG"
```

Use the digest of the actual distributed archive, obtained through a trusted channel. Pin the matching rules revision. In the consumer's `MODULE.bazel`, keep the SDK registration and add one archive per execution platform.

```starlark
native_tools_archive = use_repo_rule("@rules_msbuild//msbuild:native_tools.bzl", "native_tools_archive")
native_tools_archive(
    name = "host_tools",
    runtime_identifier = "linux-x64",
    urls = ["https://artifacts.example.org/v1/rules-msbuild-tools-linux-x64.tar.gz"],
    sha256 = "REPLACE_WITH_ARCHIVE_SHA256",
)
register_toolchains("@host_tools//:tools")
```

The archive contains the three executable files, their individual checksums, the execution runtime identifier and redistribution notices under `licenses/`. Bazel verifies the archive before extraction and rejects a different identifier. The host check utility is available as `@host_tools//:Tooling` (or `Tooling.exe` on Windows).

## SDK action inputs

The execution toolchain exposes `components.host`, `runtime`, `compiler`, `targets`, `nuget`, `packs`, `optional` and `other` as file sets. `tc.runtime` combines the host and CoreCLR. Managed tool bootstraps and shared-restore C# builds use `tc.managed`, excluding separately declared F#, NativeAOT compiler packs and templates. Shared restore also omits independently declared Roslyn `bincore` files. A whole directory artifact remains indivisible. Keep SDK targets and their symlink destinations together. General builds continue to use `tc.sdk`.

## Application shortcut

Use `msbuild_app` once in the root BUILD file of a single-framework workspace with a registered SDK. On the first run omit the generated load and the `graph` argument. Run `bazel run //:sync`, then add both and commit the generated files.

```starlark
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_app")
load(":graph.generated.bzl", "app_graph")

msbuild_app(
    name = "app",
    graph = app_graph,
    project = "App/App.csproj",
    tests = ["Tests/Tests.csproj"],
)
```

Use `bazel run //:app`, `bazel test //:tests` and `bazel build //:publish`. Publish exports the selected project under `bazel-bin/publish.layout`. Use `library = True` for a buildable library layout instead of an executable. Omit `tests` for no test target. For multiple executable test projects, `//:tests` runs the suite. The macro reserves `sync`, `update`, `upgrade`, `explain`, `profile`, `graph`, `publish_graph`, `publish`, their helper targets and any test labels. Pass `package_lock = "@nuget//:packages"` for a [registered NuGet inventory](#nuget-updates). This adds `//:update_packages` and wires the inventory into Sync. Use the explicit rules below for multiple locks, multi-targeting or custom test protocols.

Pass `mappings = "mappings.json"` to opt into [reviewed source patterns](#sync). Otherwise run `bazel run //:sync` after adding, removing or renaming inputs. `bazel run //:sync -- --check` reports the first changed contract field and lists up to ten additions or removals in a changed input list.

## Explain an incremental build

In an initialized workspace or one using `msbuild_app`, run the following before and after a source edit. Run it **before** building the app another way so it can observe the actions.

```bash
bazel run //:explain
# Edit a declared source file, then repeat.
bazel run //:explain
```

The command calls `bazel build` on the application or library target from the workspace root. Set `RULES_MSBUILD_BAZEL` to the absolute path of a Bazel executable or wrapper if needed. The inner build uses its own defaults and workspace configuration. To compare two existing Bazel JSON execution logs, use `bazel run //:explain -- before.json after.json` with workspace-relative or absolute paths. This mode skips the inner build and leaves history unchanged. For explicit rules, load `msbuild_explain` from `@rules_msbuild//msbuild:sync.bzl` and declare `msbuild_explain(name = "explain", target = "//:app")`.

Each recorded action shows the mnemonic, target, runner and cache result. Up to 20 workspace input changes are shown per action compared with its previous observation. A warm build can produce an empty log, which leaves history intact. A file change is evidence of a different input. Generated files, toolchains, flags and cache availability can also affect reuse. An empty log cannot prove a remote hit.

The temporary execution log can contain private arguments and environment values. The command deletes it on exit and saves only action identifiers, workspace paths and hashes under the user's local application data directory in `rules_msbuild/explain`. Set `RULES_MSBUILD_EXPLAIN_DIR` to an absolute directory to isolate history. Keep manually recorded logs private.

## Profile a build

Run `bazel run //:profile` before building the app another way. It times the same inner Bazel build as [explain](#explain-an-incremental-build) and summarizes recorded actions by mnemonic, runner and cache result. The elapsed time includes the inner Bazel invocation. Cumulative action durations can overlap. A graph action may compile many projects. Empty logs show no recorded actions and missing durations show as unknown.

Use `bazel run //:profile -- execution.json` to read an existing Bazel JSON execution log without invoking another app build. The log alone cannot measure end-to-end elapsed time. For explicit rules, load `msbuild_profile` from `@rules_msbuild//msbuild:sync.bzl` and declare `msbuild_profile(name = "profile", target = "//:app")`.

## Initialize an existing project

In a trusted SDK-style workspace, use a reviewed rules checkout containing `@rules_msbuild//:init`. The 0.1.0 release predates this target. With the rules checkout at `../msbuild-bazel`, start with the following `MODULE.bazel` and match the exact SDK version to your root `global.json` if present.

```starlark
bazel_dep(name = "rules_msbuild", version = "0.0.0")
local_path_override(module_name = "rules_msbuild", path = "../msbuild-bazel")

dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
dotnet.sdk(name = "dotnet", version = "11.0.100")
use_repo(dotnet, "dotnet")
register_toolchains("@dotnet//:all")
```

Run with Bazel 9.3.3 from a workspace without a root BUILD file.

```sh
bazel run @rules_msbuild//:init
bazel run //:app
bazel run //:sync -- --check
```

Init evaluates local C#, F# and Visual Basic projects in Release. It chooses a single executable plus [managed tests](#tests), executable tests named `Tests` or ending in `.Tests`, or a lone library. It skips links, hidden directories, `bin`, `obj`, `node_modules` and `bazel-*`. For multiple applications or a subset, specify the entry projects on the **first** invocation. ProjectSync follows their project references.

```sh
bazel run @rules_msbuild//:init -- --project App/App.csproj --test Tests/Tests.csproj
bazel test //:tests
```

For projects with custom build logic, pass one workspace-relative JSON file with `--mappings`. This works with automatic discovery, project selection, `--workspace` and `--solution`. Init applies mapped properties during discovery and restore, checks the reviewed contracts during Sync and records the path for `//:update`. Commit the file alongside the generated declarations.

For example, copy the [Dapper mapping](../tests/graph_build/upstream/dapper.json) to `mappings.json` for the [tested Dapper configuration](performance.md#dapper-with-reviewed-mappings). Review custom targets and their inputs again if a document digest changes.

```sh
bazel run @rules_msbuild//:init -- --mappings mappings.json --project Dapper/Dapper.csproj
bazel build //:app
```

With `PackageReference` in a selected project or its references, Init resolves packages online using your authored root `NuGet.Config`. Configure a trusted HTTPS V3 source before starting. Central versions in `Directory.Packages.props` are supported. Init stages native locks and `nuget.lock.json`, evaluates the graph with the resolved archives offline, then appends the `nuget` registration to `MODULE.bazel` and writes the declarations. Reserve the name `nuget` and commit all lockfiles. Existing locks or NuGet registrations require [explicit setup](#nuget-updates). For later dependency changes run `bazel run //:update_packages` then `bazel run //:sync`.

For a library use `bazel build //:app`. Review and commit `BUILD.bazel`, `graph.generated.bzl`, `graph.generated.json` and the module files. Init refuses to overwrite existing declarations. Use [update](#refresh-a-workspace) for later changes or [sync](#sync) for a graph with manually maintained declarations. Once the root package exists, you can replace the initial SDK version with `global_json = "//:global.json"` for [SDK selection](#sdks).

### Multiple applications

After SDK registration, initialize all discovered projects or use a solution as an explicit project list. Choose one command in a new workspace.

```bash
bazel run @rules_msbuild//:init -- --workspace
# Or select the projects listed in a solution.
bazel run @rules_msbuild//:init -- --solution Example.slnx
```

Init accepts .csproj, .fsproj and .vbproj entry points. For mixed solutions
it lists unsupported entries before evaluating any project. Select an
individual supported root with `--project` if its dependencies are supported.

The initializer emits `msbuild_workspace` with named `apps`, `libraries` and `tests` dictionaries mapping labels to paths. It lowercases each project filename, drops the extension and replaces punctuation with underscores. A project named `Tests` gets `project_tests`. Resolve collisions by declaring the mappings explicitly. Solution selection reads .sln or .slnx membership only. It uses Release and follows referenced projects. Use the dedicated solution graph for solution-specific build configuration.

For App, Worker and a shared Library, run `bazel build //:workspace`, `bazel run //:worker`, `bazel build //:library` or `bazel build //:worker_publish`. Build and test targets share one graph. The per-app publication layouts share a separate Publish graph. `bazel test //:tests` selects all declared tests.

### Refresh a workspace

Run `bazel run //:update` after changing project membership, package versions or graph inputs. Use `bazel run //:update -- --check` to report stale files without publishing changes. Bazel itself may refresh its module lock before the command starts. Use `--lockfile_mode=error` on the outer invocation for a strict check.

Both shortcuts stage the workspace beside the original, refresh registered NuGet packages online and run Sync in a separate Bazel output base. The updater checks that the original inputs are unchanged before publishing changed locks and graph files. A failed staged command leaves them untouched. Use a trusted checkout with a writable parent, ordinary files and workspace-relative inputs. Set `RULES_MSBUILD_BAZEL` to an absolute Bazel launcher path when needed. The launcher must forward startup options including the private output base.

Init records its selection and a checksum in the first comment of BUILD.bazel. Update repeats that selection and refreshes discovered targets. For manual target ownership, remove that comment before editing. Authored BUILD files and older workspaces without the comment retain their targets. Switching between a package-free project and a NuGet inventory requires changing registration explicitly. For a quick offline source check without package updates, use `bazel run //:sync -- --check`.

### Upgrade an exact SDK pin

With either application shortcut, register the downloaded SDK using `global_json = "//:global.json"` and set `sdk.rollForward` to `disable`. After reviewing the new version, run

```bash
bazel run //:upgrade -- --sdk 11.0.101
bazel test //:tests
```

Upgrade uses the [workspace update](#refresh-a-workspace) staging area. It replaces the SDK version in the staged global.json, resolves registered NuGet dependencies, runs Sync, verifies the selected SDK and builds `//:graph` before publishing changes. It keeps comments and unrelated fields. Review the resulting diff and run your tests separately. This workflow requires an available SDK for the execution platform. The source SDK continues to require its own checked-in producer pins. For roll-forward policies use the [SDK policy updater](#sdks).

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

Bazel runs ProjectSync directly with a parameter file listing the declared sources. ProjectSync links those files on POSIX and copies them on Windows. It stages producer and package bindings and writes the two declarations directly to the Bazel output tree. Restore and compiler qualification use a writable private copy.

Bazel caches the complete declared sync preparation action. On a miss, ProjectSync performs fresh offline Restore and compiler qualification in a private writable workspace. There is no separate qualification store or Build seeding. Configure Bazel's remote cache as described in [graph caching](#graph-caching).

Complete inventories exclude unselected compiler edges from invalidation while keeping graph execution and noncompiler dep roles. Fresh builds verify `ReferencePathWithRefAssemblies`; SDK and declared package/file inputs remain declared action inputs. Custom task reads and Pack/Publish-specific selections still need contracts; unsupported boundaries keep conservative keys.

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

Pack and Publish use their ordinary SDK target graphs in fresh Bazel actions. Bazel can cache each entire action independently.

```starlark
app_graph(name = "package", target = "Pack")
app_graph(name = "publish", target = "Publish")
```

### Mappings

Use `projectDefaults`, project-path `projects`, `frameworkOverrides`, and root `entryProperties` (graph-wide properties go in `projectDefaults.properties`). Unknown/duplicate fields, unsafe paths, and changed document attestations fail.

| Contract fields | Purpose |
| --- | --- |
| `documents`, `inputItems`, `evaluationItems` | Attested target/task documents and extra reads |
| `inputDirectories`, `temporaryDirectories`, `outputFiles` | Input trees, private scratch, owned products |
| `preparedRestore`, `restoreInputs`, `restoreOutputs` | Separate Restore contract (inferred for closed standard SDK projects without package/custom hooks, or reviewed explicitly) |
| `referenceBoundary`, `implementationDependencies` | Qualified compiler boundary; conservative task/tool edges |
| `compilerReference`, `compilerReferences`, `compilerReferencesComplete` | Producer artifact, consumer selections, complete-inventory assertion |
| `dependencyCopies` | Consumer DLL/PDB/XML destinations mapped to graph/locked-package sources |
| `compileGlobs` | Reviewed C# source membership per configured project |

Existing workspace files named by reviewed `evaluationItems` are definition inputs for Build and prepared Restore (preserving glob membership outside the graph; scalars stay metadata).

Manual `compilerReferencesComplete: true` requires `referenceBoundary: true` and all SDK-selected project DLLs (partial maps keep conservative transitive keys). Implementation DLLs belong in `compilerReferences` when Csc reads them; extra task/tool reads belong in `implementationDependencies`.

`dependencyCopies` accepts MSBuild expressions (package sources require prepared Restore) and declares the expected dependency-copy ownership. The SDK still chooses build copies; the runner verifies the resulting products.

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

Use `app_graph(name = "editor", target = "DesignTimeBuild")` to export compiler inputs for single-framework C# SDK projects. Run `bazel build //:editor` and read `bazel-bin/editor.graph/report.json`. Each entry in `projects` identifies a project by its workspace-relative path and global properties. It includes Compile items, resolved references, project references, compiler arguments, and defined constants. Resolve relative Compile paths from the staged project directory. Expand `{workspace}` to `bazel-bin/editor.graph/workspace` and `{sdk}` to the matching SDK root. Project assembly references can point to another entry's `targetPath` or `targetRefPath`; bind those to the source project. The target uses a fresh graph. For the canonical Zed / `csharp-ls` snapshot procedure, see [examples/graph-editor/README.md](../examples/graph-editor/README.md); see [graph editor snapshot qualification](support.md#graph-editor-snapshots) for measured scope and limits.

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

This option covers plain SDK C# Build graphs with explicit source files, a single configuration per project path, fresh Restore and standard library references. Use the whole graph for solutions, multi-targeting, packages, analyzer project references, custom reference metadata or outputs, prepared Restore, retained intermediates. ProjectSync omits the selection parameters for ineligible graph shapes. Unsupported bindings detected during analysis or execution fail the build.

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

Set `share_restore = True` on a partitioned `app_graph` to cache offline Restore. If the groups have no dependencies on each other, Bazel restores them independently from their selected contracts. Otherwise the graph shares a single Restore action. Projects in separate top-level folders publish individual `obj` trees so each build consumes only reachable projects' assets. Restore consumes the SDK, runner, contract, shared files and project definitions. Source body edits reuse its portable assets. Re-sync after changing definitions or file membership. This opt-in requires ordinary POSIX actions, default `obj` paths and plain single-configuration `Microsoft.NET.Sdk` projects with no packages, custom imports, targets, explicit Restore settings or source-dependent restore inputs. Leave it off for stable paths, Windows, or a plan that stays whole.

For shared restore, sync also records the SDK-expanded project references when every project uses the same framework, default reference metadata and no documentation file. Eligible consumers load only their own projects and pass external products to SDK assembly resolution. The report exposes `ownedOnly` and `evaluatedProjects`. Older contracts and ineligible references retain SDK project evaluation.

With `DisableTransitiveProjectReferences=true`, shared restore can also keep intermediate implementations and copy indexes off a single consuming project's compile action. This requires unique assembly names, reference assemblies throughout, and external libraries whose own references are leaves. Producers publish the project assembly names used by their IL in metadata order. The SDK uses these names to include indirect runtime dependencies without exposing them to C# as direct references. A body edit preserving those edges and the public surface only refreshes the runtime layout downstream. Changing the edges or a direct reference DLL invalidates the consuming action. Deeper closures and mixed ownership retain SDK probing.

With a complete compiler reference inventory, the consumer can report private indirect reference DLLs through Bazel’s `unused_inputs_list`. The SDK still reads the DLLs when the action runs. Producer manifests track their assembly identities and file versions for `deps.json`. A change to either still invalidates the consumer. Compiler-selected references and types exposed by direct reference assemblies retain their full DLL inputs. The runtime layout continues to use the actual implementations and symbols. See [the API edit comparison](performance.md#pruning-private-transitive-references).

With the default per-group restore, a group with one entry, external dependencies and at least 32 projects in its dependency closure can use NuGet static graph Restore. This applies to plain `Microsoft.NET.Sdk` graphs without package references, extra definitions, custom targets or explicit Restore settings. Older contracts keep their previous Restore behavior. To opt out, set `RestoreUseStaticGraphEvaluation` to `"false"` in `projectDefaults.properties` and sync again. On macOS and Linux, newly synchronized plain SDK selections with multiple roots and identical global properties can share one ordinary NuGet walk. A global `RestoreUseStaticGraphEvaluation=false` permits this. Other Restore settings, custom targets, locks, unsupported paths or a long argument list keep per-root Restore.

With `profile_build = True`, the group report distinguishes `staticGraphRestore`, `batchRestore` and `restoreEntry`. It counts direct project loads under `partitionProjectLoad` and `externalProjectLoad`. The `projectEvaluation.bytes` counter measures process-wide managed allocations during graph construction. See [Restore measurements](performance.md#restore-and-evaluation-across-partitions) and [the SDK benchmark](performance.md#partition-costs-with-a-produced-sdk).

### Direct sandbox inputs

After `bazel run //:sync`, eligible partitions using the macOS ARM64 execution SDK default to direct sandbox builds with `share_restore = True` or `cache_restore = True`. Existing wrappers retain their previous defaults until regenerated. Set `sandbox_inputs = False` to stage private copies, or `True` to require direct execution. An automatic plan that stays whole uses staging by default.

Bazel runs GraphBuild directly. MSBuild reads declared sources through sandbox links and writes `bin`, `obj` and NuGet state in the disposable action directory. One Bazel action validates the selection and emits a separate contract for each partition. Each build consumes its own contract. Shared inputs and Restore products can still invalidate multiple groups.

For synchronized references with shared or cached Restore, the runner also reads reference assemblies and dependency metadata through Bazel input links. SDK probing that needs adjacent implementation DLLs retains staging. Reports count direct source inputs in `sandboxInputCount` and directly bound generated inputs in `directReferenceCount`.

Portable partitions use one MSBuild node per action. Bazel schedules the groups with an estimate of one CPU and 1 GiB per action. These are scheduling estimates, not process limits. Whole-graph and isolated builds retain their node policies.

Direct sandbox actions honor `--action_env=DOTNET_PROCESSOR_COUNT=1` to
limit how many processors the .NET runtime reports to each runner and compiler.
Bazel still controls concurrent actions with `--jobs` and `--local_resources`.
This setting affects the graph action key and is visible to MSBuild tasks.
Omit it to use the runtime's normal processor detection.

Combine with `share_restore = True` for package-free graphs or `cache_restore = True` for [qualified locked graphs](#partitioning-a-locked-graph) to reuse one Restore across all groups.
Bazel owns reuse of direct and staged graph actions. The runner reports direct sandbox input and reference counts and verifies declared products.

Direct execution requires a local symlink sandbox under the default Bazel output base, a fresh Build, one project directory per top-level folder, standard `bin` and `obj` paths and a synchronized graph eligible for batched Restore or partitioned package Restore. Shared inputs are limited to `global.json` and, for locked partitions, native NuGet lock files. Use ordinary staging for custom targets, generated sources, remapped inputs, stable paths, remote execution or Windows. Direct actions can use Bazel’s remote cache. Explicit direct execution rejects unsupported layouts.

The runner checks input links against the expected execroot paths and verifies input digests again after MSBuild. A writable target behind a symlink can still be changed by a task. Set `sandbox_inputs = False` if a build could write to its sources or if the local sandbox is disabled. See [benchmark and checks](performance.md#direct-reads-in-the-bazel-sandbox).

### Automatic partitions

Regenerate the graph and request the synchronized plan on the Build target. [Eligible inferred locked graphs](#partitioning-a-locked-graph) already use their plan by default.

```starlark
app_graph(name = "graph", partitions = "auto")
```

ProjectSync emits the [chosen ownership](#planning-partitions) into the generated wrapper. Bazel uses the same rules, assembly boundaries, labels and aggregate outputs as [explicit partitions](#explicit-partitions). Keep consumers on `:graph`. Generated group names may disappear after a resync. Pin groups in the mappings to keep particular members together under a stable name. A dictionary passed to `partitions` replaces the plan for that target. Omitting the option keeps the original whole graph.

Automatic selection uses plain synchronized C# graphs on fresh Build. It falls back to a whole graph for unsupported inputs, other targets, retained intermediates. A small or unprofitable selectable Build stays whole with split outputs so artifact consumers still work. Do not combine automatic selection with `entry_projects` or `external_projects`. Run ProjectSync with `--check` to detect a stale plan. Source-body edits and host concurrency do not change the generated grouping.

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

The planner walks consumers before dependencies, keeps shared projects under one owner, and packs single-consumer dependencies with their parent while preserving branches below a fan-out root. It tries the size limit and smaller caps of 32, 16 and 8. Group names derive from the owning project's path. Unpinned graphs below 32 projects stay whole unless you supply a partition profile. Set `maxPartitions = 1` to keep a profiled graph whole. A split must improve the estimated cost of one clean build plus four edits and stay within 5% of the whole graph's estimated clean time. The [cost model](performance.md#partition-workload-and-graph-report) is a selection heuristic, not a timing guarantee.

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

With a profile the planner considers up to eight unpinned, single-consumer libraries whose combined body and API edit frequency exceeds twice the graph average and whose consumers can use a reference assembly. It scores isolating these libraries cumulatively (`profile isolation`). When API edits have positive weight, it also tries keeping each library with its consumer and moving the other members of their group into a separate action (`profile pair`). This lets an API edit rebuild both projects together. Each pair is evaluated independently against the regular plan. Estimated clean cost must stay within 5% of the regular candidate. No timing files or local history are read during sync. See [calibration instructions](performance.md#calibrating-a-partition-profile).

### Cache locked package Restore

After [setting up a package lock](#nuget-updates), regenerate the graph with `bazel run //:sync`. For an eligible whole graph, request a separate Restore on the generated Build target.

```starlark
app_graph(
    name = "app",
    cache_restore = True,
    linux_stable_paths = False,
)
```

`bazel build //:app_restore` runs offline Restore alone. `bazel build //:app` depends on its output tree. Bazel keys Restore on the SDK, runner, synchronized contract, definitions, native locks, validated archives, other declared inputs and Compile file names. Restore sees empty files for ordinary Compile items. **Only opt in if evaluation and Restore, including package targets, never read the contents of those items.** Declare any such reads in `msbuild_sync(package_inputs = [...])` to keep those files content-keyed. Run sync after changing file membership or project definitions.

Restore caches the assets JSON, generated NuGet props and targets, and package files. Build rebinds paths in its private workspace. For plain managed libraries, Restore keeps the union of the `lib` and `ref` folders NuGet selected across all projects and target frameworks, including adjacent documentation and symbols. It omits the duplicate archives. Build links individual read-only payloads into the workspace, copies writable files and regenerates local NuGet metadata. It verifies link targets and file contents again after Build.

For locked partitions that do not use package XML documentation, pass
`--action_env=NUGET_XMLDOC_MODE=skip` to Bazel. Only the scoped Restore
action forwards this setting to NuGet. Omit it for documentation consumers.
The default retains selected XML files.

Treat the [reduced tree](performance.md#cached-package-restore) as an internal Build input. Use `@nuget//:archives` for original packages. If a project needs the whole package, set `GeneratePathProperty="true"` on its package reference and resync. An exposed package path, package build logic, analyzers, native assets or an unrecognized layout keeps the entire graph on the full private-copy path. With `profile_build = True`, inspect `operations.packageLink` and `operations.packageCopy` in the graph report for counts and logical bytes.

Sync still runs its own qualification. The graph report sets `cachedPackageRestore` when using this tree. Check the Bazel execution log for actual hits.

This option covers ordinary POSIX Build with a nonempty locked inventory, standard `Microsoft.NET.Sdk` C# projects, one configuration per project path and default `obj` asset paths. Sync omits the option for unsupported shapes such as custom Restore hooks, solutions, dynamic Compile mappings, explicit prepared Restore or tool bindings. Retained intermediates, Pack and Publish use their existing paths.

#### Reference inference

For a reviewed C# project graph, set `infer_references = True` on `msbuild_sync` with complete `srcs` and a default package lock. Use `projectDefaults.referenceBoundary = true` and set `DisableTransitiveProjectReferences` to `"true"` in the mapped properties. Save the full Sync outputs, then run inferred Sync and review the generated changes. The wrapper can now select different defaults. Repeat inferred Sync with `--check`. Keep the normal Build in validation. Inference skips compilation and cannot diagnose C# errors.

For a single entry project, you can also set
`projectDefaults.properties.RestoreUseStaticGraphEvaluation` to the string
`"true"` in the sync mappings. This passes the same global property to NuGet
during Sync and cached Restore. Keep this choice in the mapping for both full
and inferred qualification. The optimization requires declared sources, a
locked package build and reference resolution. Project-authored Restore
overrides and multiple entry points remain outside this opt-in.

In this mode `.cs` paths in `srcs` must be plain Compile inputs. Sync sees names and empty placeholders for globbing. Build gets the real files. Editing C# content reuses Sync, while adding or removing files changes its key. Use full qualification if evaluation, Restore or other items depend on source contents. The inferred path rejects authored property functions and C# files used as resources.

This mode uses the evaluated SDK reference assembly paths for direct references and the SDK's `ResolveLockFileCopyLocalFiles` target for entry package copies. It assumes all reachable libraries contribute standard DLL and PDB runtime copies. The runner still checks compiler inputs against actual Build results. Use full qualification for custom targets, nonstandard references, extra imports, multi-targeting or packages with build logic. Unsupported shapes fail with a diagnostic. See the [measured scope](performance.md#sync-without-compilation).

#### Partitioning a locked graph

After [reference inference](#reference-inference), a synchronized C# graph with qualified compiler references, a supported sandbox layout and a nonempty plan can use `app_graph(name = "app")`. The generated wrapper selects the planned groups on ordinary Build. Portable POSIX executors cache one Restore. Eligible macOS ARM64 actions also read sources directly. Windows and automatic stable Linux execution keep staging and run Restore in each group. The stable fallback has an analysis test. Windows execution of this plan is unqualified.

Set `partitions = None` or `cache_restore = False` alone to keep the ordinary whole graph. Set `sandbox_inputs = False` to keep the automatic plan with staging. An explicit partition or Restore choice, custom runner, debug source root, retained intermediates, explicit stable paths or another target bypasses these defaults. See the [73-project comparison](performance.md#inferred-locked-graph-defaults).

For explicit control of a reviewed single-framework library graph, set `projectDefaults.referenceBoundary` to `true` in the sync mappings, keep compiler reference qualification enabled, and resync. Use `app_graph(name = "app", cache_restore = True, partitions = "auto")` or supply an [explicit plan](#explicit-partitions). All groups share `:app_restore`. Resync to give each group only its own project `obj` trees and the package trees NuGet resolved for those projects, including transitive packages. Leave `share_restore` for package-free graphs. Without a supported automatic plan the graph stays whole.

On the qualified Linux platform, use `linux_stable_paths = True` with explicit partitions and omit `cache_restore` to run locked Restore inside each graph action. Regenerate the sync wrapper before using this [stable Linux plan](performance.md#stable-linux-partitions).

Use locked partitions only for standard managed references with default project metadata, matching target frameworks and no XML documentation outputs. All packages must qualify for the reduced library layout. If Restore detects a package requiring the full tree, remove the partition plan. The runner checks the actual compiler inputs and assembles runtime copies from their producing targets. See [direct sandbox defaults](#direct-sandbox-inputs) for eligible Mac builds. See the [locked graph benchmark](performance.md#locked-graph-partitions).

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

`platforms` defaults to Linux/macOS ARM64/x64. Windows is opt-in with `platforms = ["win-x64"]` or `["win-arm64"]`; metadata resolution selects the verified ZIP archive and declares `dotnet.exe`. Native Windows execution has a separate bootstrap qualification gate; see [support limits](support.md). Optional `metadata_urls` sets `releases.json` mirrors (changing creates a separate resolution). See [qualified SDKs](support.md#qualified-sdks).

### Check the local build environment

Run `bazel run @dotnet//:doctor` before the first app build. Substitute the repository name from `use_repo`. The command resolves module metadata and reads the selected versions, host platform and available space without building the SDK. Source builds also check the Ubuntu version, build utilities, user IDs and namespace support. This probe cannot guarantee that nested Bubblewrap mounts will work.

Doctor uses Bash and invokes `bazel info --announce_rc output_base` from the workspace. Set `RULES_MSBUILD_BAZEL` to an absolute launcher path if needed. Forward custom startup options after `--`, for example `bazel --output_base=/work/base run @dotnet//:doctor -- --output_base=/work/base`. Cache hints report options seen in rc output and omit values. Command-specific overrides, connectivity and cache hits require separate checks.

For a read-only storage breakdown, run `bazel run @dotnet//:doctor -- --storage`. It measures allocated KiB under `external`, `execroot` and `sandbox` in the output base. It skips missing directories and does not follow symlinks. Stop active builds before measuring. Scanning a large tree can take time. Put any forwarded startup options after `--storage`. Separately configured caches and other workspaces require separate measurement.

### Choose the SDK and application runtime

Keep `use_repo(dotnet, "dotnet")` and `register_toolchains("@dotnet//:all")` unchanged. For example, select the component SDK with standalone CoreCLR and application packs using

```starlark
dotnet.sdk(
    name = "dotnet",
    global_json = "//:global.json",
    source = True,
    runtime = "standalone",
)
```

| Selection | Compiler | App runtime and packs |
| --- | --- | --- |
| Neither option | Verified download | Bundled |
| `source = True` | [Component SDK](#cache-sdk-components-separately) | Bundled |
| `runtime = "standalone"` | Pinned download | Standalone CoreCLR |
| Both options | Component SDK | Standalone CoreCLR |

The three source-based combinations require Ubuntu 26.04 ARM64 and the exact SDK version 11.0.100 in `global.json` or `version`. They default to `platforms = ["linux-arm64"]`, use the checked-in pins and do not roll forward or accept metadata mirrors. The standalone option selects the [developer packs](../examples/runtime-packs/README.md) for console applications. Use the [web example](../examples/standalone-aspnet-11/README.md) for an ASP.NET Core host. The compiler keeps its own runtime.

Use `@dotnet//:runtime` for the selected app runtime. For standalone mode, `@dotnet//:layout` is the composed compiler layout. Reserve the suffixes `_standalone` and `_compiler` for the producer repositories. Keep separate declarations for custom names, independent artifact exports or the full reference build.

### Build SDK 11.0.100 from source

In a development checkout, replace the downloaded SDK registration with:

```starlark
dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
dotnet.source_sdk(name = "dotnet", version = "11.0.100", platforms = ["linux-arm64"])
use_repo(dotnet, "dotnet")
register_toolchains("@dotnet//:all")
```

Only the exact version and single platform shown are supported. The platform defaults to Linux ARM64. Use a separate name for other SDK or runtime declarations. The extension also reserves the suffixes `_controller`, `_inputs` and `_native` for this name. Keep the application SDK pin in global.json aligned. The [standalone example](../examples/source-sdk-app/README.md) lists host requirements and commands.

Use `@dotnet//:layout` for the SDK tree and `@dotnet//:dotnet` for its executable. The SDK toolchain consumes the declared files and directories directly. Only `bazel build @dotnet//:archive` requests a distribution tarball. The bootstrap downloads and the upstream build’s internal package and component archives remain separate inputs.

#### Cache SDK components separately

Set `components = True` on `dotnet.source_sdk` to split the signed VMR build on Ubuntu 26.04 ARM64. The default remains the full build. Keep the same repository name, toolchain registration and app targets.

| Bazel action | Work | Inputs from previous stages |
| --- | --- | --- |
| `SourceSdkComponentRuntime` | Build the runtime and its prerequisites | None |
| `SourceSdkComponentCompiler` | Build the remaining SDK dependencies, including Roslyn, MSBuild, F# and ASP.NET Core | Runtime packages, assets, reference packages and repository manifests |
| `SourceSdkAssemble` | Compile the SDK, generate the installer layout and run the VMR finish checks | Both component trees |

For a separate F# cache entry set both `components = True` and `split_fsharp = True` on `dotnet.source_sdk`. The runtime stage feeds `SourceSdkComponentFsharp` and `SourceSdkComponentCompiler` independently. The SDK assembly consumes all three trees. Bazel can run the two compiler branches concurrently. Use `--jobs=1` to limit peak storage and memory at the cost of serial execution. Each branch extracts its own copy of the pinned sources and toolchain. This split targets stage reuse, and adds work to a cold build.

Every stage uses the same signed source and offline bootstrap inputs. Changing either invalidates all stages. Bazel tracks each stage separately, and changes under the app do not affect any SDK stage. Repository builds within a stage still run together. The runtime packages in this graph use the VMR release metadata required by the SDK build.

To publish with the separate standalone runtime and its packs, follow the [component SDK and pack example](../examples/runtime-packs/component/README.md). This selection applies to the application. The compiler still runs on its own VMR runtime.

Run `bazel build @dotnet//:layout --output_groups=components` to stop before SDK compilation. Use `--output_groups=+profile` with the layout build to include diagnostic tar files containing `build.time` and `repositories.log`. Those reports are separate from the product inputs.

### Standalone CoreCLR runtime

On Linux ARM64, add this declaration to the dotnet extension. The runtime build and package test use a separate pinned SDK 11.0.100. Neither requires a registered application SDK. To compile an app, register its SDK separately as in the [standalone app](../examples/source-runtime-app/MODULE.bazel).

```starlark
dotnet.source_runtime(name = "app_runtime", version = "10.0.0", kind = "coreclr", platforms = ["linux-arm64"])
use_repo(dotnet, "app_runtime")
```

Set `runtime_host = "@app_runtime//:runtime"` on the binary or test. For net10.0 with SDK 11, set `package_lock = "@app_runtime//:targeting_packs"` on the app graph and record both reference package digests in the [contract](../examples/source-runtime-app/contract.json). The [project](../examples/source-runtime-app/App.csproj) disables apphost generation and requests the exact runtime version.

The `coreclr` producer builds dotnet/runtime without the SDK distribution or ASP.NET Core. This is the default for 10.0.0. For [standalone 11.0.0](../examples/standalone-runtime-11/README.md), change the version and keep `kind = "coreclr"` explicit. SDK 11 already supplies net11.0 targeting packs, so omit the app package lock for a package-free project. Targets include `:native_products`, `:runtime`, `:runtime_package` and `:package_test`. The extension reserves the suffixes `_bootstrap`, `_native`, `_native_tools` and `_packages` plus the package archive names. Set `system_bwrap = True` only when the system Bubblewrap must launch the sandbox and matches the declared package.

For .NET 11 Linux ARM64, `:targeting_packs`, `:runtime_packs` and `:apphost_packs` each expose one pack directory containing `11.0.0/`. Register `@app_runtime//:pack_sdk_registered` as the compiler to select those packs for Publish, as in the [developer packs example](../examples/runtime-packs/README.md). The compiler and its own execution runtime still come from verified SDK 11.0.100. For framework-dependent execution use the declared standalone runtime (`:runtime` or `:layout`).

#### Standalone ASP.NET Core

On Linux ARM64, the [web example](../examples/standalone-aspnet-11/README.md) adds a source-built ASP.NET Core shared framework and reference pack to the standalone .NET 11 runtime. Omitting `kind` or setting `kind = "aspnetcore"` still selects the full distribution for 11.0.0.

```starlark
dotnet.source_runtime(name = "dotnet", version = "11.0.0", kind = "aspnetcore-standalone")
use_repo(dotnet, "dotnet")
register_toolchains("@dotnet//:pack_sdk_registered", "@dotnet//:runtime_registered")
```

Register both toolchains when building and running a framework-dependent app on the same platform. The first compiles apps using SDK 11.0.100 with the source-built packs. The second runs apps from the same build of both shared frameworks. The explicit `:runtime` and `:layout` targets remain available without registering an app compiler. This option adds `:aspnet_targeting_pack` and reserves the repository suffix `_web`. Request `:runtime_package` to export the combined runtime archive. The CoreCLR-only `:package_test` is unavailable for this layout.

`msbuild_runtime_layout(base_layout = ...)` can add `Microsoft.AspNetCore.App` to a typed `Microsoft.NETCore.App` layout with the same runtime version and platform. The combined layout retains both receipts. The in-tree ArtifactTools writes the ASP.NET Core runtime configuration.

To refresh the [project inventory](../msbuild/source_runtime/11.0.0/aspnet/projects.json), extract the [pinned archives](../msbuild/source_runtime/aspnet.bzl) on a POSIX host in a fresh directory as `upstream/`, `arcade/` and `runtime/` with the pinned MessagePack submodule under `upstream/src/submodules/`. Run `bash scripts/dotnet.sh run --file scripts/aspnet/lock-aspnet.cs -- /path/to/extracted` from the checkout. Review project inputs, membership and tokens against the upstream framework declarations, then rerun the web example. Consumer builds use the checked-in inventory.

#### Product identity

Load `MSBuildProductInfo` from `msbuild/defs.bzl`. SDK toolchains and `MSBuildRuntimeInfo` expose it as `product`. Compare `runtime_identifier`, `runtime_version`, `sdk_version` and `frameworks` before composing products. Official downloads carry the verified archive `integrity`. Source products carry `source_revision`. A runtime bound to a typed layout inherits its identity and rejects conflicting versions, platforms or replacement provenance.

`signed` and `ready_to_run` describe producer claims. Unknown values are `None`. The standalone CoreCLR build declares both false. Its package test checks managed assemblies for Authenticode certificates and native headers. This does not verify publisher trust or strong names.

#### Refresh a standalone runtime pin

This is a maintainer step. Start with the reviewed dotnet/runtime source and the qualified ProjectSync workspace for the target version. The workspace must contain `NuGet.config`, `nuget.lock.json`, all project lock files in their original locations, `graph.generated.json`, `graph.generated.bzl` and the `runtime-product.json` selected by upstream MSBuild. Use the full source tree before pruning inputs. The traversal lock is needed even though the final graph omits it.

```sh
bash scripts/dotnet.sh run --file scripts/lock-runtime.cs -- "$workspace" msbuild/source_runtime/10.0.0/linux-arm64
```

The exporter checks the SDK, platform, package digests, NuGet configuration and framework membership. It stores repeated project lock lines once. For 11.0.0, use the matching version directory and include the source tree. The exporter adds 22 translation and API compatibility files to the ProjectSync shared and Restore inputs for the isolated build. Review the source pin separately, regenerate twice into fresh directories and compare the results. Rebuild the app and run both forced tests before changing a pin.

### Run with a source-built .NET 11 runtime

Keep the compiler toolchain registered separately. Add this declaration to the same extension and import the runtime repository.

```starlark
dotnet.source_runtime(name = "app_runtime", version = "11.0.0", platforms = ["linux-arm64"])
use_repo(dotnet, "app_runtime")
```

Set `runtime_host = "@app_runtime//:runtime"` on `msbuild_graph_binary` or `msbuild_graph_test`. The [example](../examples/source-runtime-11/README.md) uses a downloaded SDK to compile. This distribution requires Linux ARM64 and 11.0.0. The default for this version is `kind = "aspnetcore"`. The producer uses the same full VMR build and repository suffixes as `source_sdk`. A separate producer name can trigger another full build. When the source SDK also compiles your app, its default runtime already uses the same build.

### Migrating archive declarations

**Breaking change.** The module extension no longer accepts `dotnet.sdk_archive` or `dotnet.runtime_archive`. Keep your repository name when moving an existing application to one of these declarations.

| Previous input | Replacement | Consumer |
| --- | --- | --- |
| Official SDK | `dotnet.sdk(name = "dotnet", version = "11.0.100")` | `register_toolchains("@dotnet//:all")` |
| Official runtime | `dotnet.runtime(name = "app_runtime", version = "11.0.0")` | `runtime_host = "@app_runtime//:runtime"` |
| SDK built from source | [`dotnet.source_sdk`](../examples/source-sdk-app/MODULE.bazel) | Register its toolchains |
| Runtime built from source | [`dotnet.source_runtime`](../examples/standalone-runtime-11/MODULE.bazel) | Register the compiler separately and set `runtime_host` |

Retain `use_repo` and replace a single `platform` with a `platforms` list. Official downloads resolve URLs, runtime versions and SHA-512 digests from release metadata. Regenerate and review `MODULE.bazel.lock` before enforcing `--lockfile_mode=error`. Source builds consume declared layouts directly. Request `@dotnet//:archive` or `@app_runtime//:runtime_package` separately for distribution.

**Private archive imports have no direct replacement.** Consumers of custom URLs, suffixless downloads or repacked SDKs must migrate before updating. A workspace that already builds its own layout can still declare a toolchain with `msbuild_sdk`. Host-path SDK repositories remain unsupported.

### Other SDK inputs

Adapters compile for the SDK's bundled framework and require C# 12, .NET 10, and MSBuild 18+ (SDK 8/9 engines unsupported; acquisition alone does not qualify old SDKs/workloads).

Hash-verified SDK repos are reproducible: `--repo_contents_cache` reuses expanded layouts across workspaces/bases, `--repository_cache` caches archives, and Bazel 9.3 adds `--experimental_remote_repo_contents_cache` (does not enable RBE; see [qualification](support.md#declared-native-preparation)).

`msbuild_sdk` wraps a downloaded or produced layout rooted beside its declared executable. Windows uses `dotnet.exe`, including runtime host entry points. Register `<name>_registered` and `<name>_runtime_registered`; a producer needs a separate bootstrap toolchain, and host-path SDK repos are unsupported. `runtime_host` selects a declared `msbuild_runtime` (`dotnet` or `corerun`) independently of compilation (newer hosts run older targets only when `runtimeconfig` allows).

For a fixed SDK layout whose contents are independent of build configuration,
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
Other platforms and standalone runner distribution are outside this check.

## Runtimes

App/test execution uses the SDK's bundled shared frameworks (including ASP.NET) by default. To override the execution host with an exact CoreCLR (or ASP.NET via `kind = "aspnetcore"`, default `"coreclr"`, kept separate even for same version/metadata URL):

```starlark
dotnet.runtime(name = "app_runtime", version = "10.0.12")
use_repo(dotnet, "app_runtime")
```

Set `runtime_host = "@app_runtime//:runtime"` on the app/test target (compilation SDK unchanged; app `runtimeconfig` controls compatibility/roll-forward). For Windows CoreCLR or complete ASP.NET ZIPs, select `win-x64` or `win-arm64` in `platforms`. Uses the same metadata, hash verification, `MODULE.bazel.lock` facts, `platforms`, `metadata_urls`, and `--lockfile_mode=error` flow as `dotnet.sdk` (recoverable without metadata when archives are in repository cache or locked URLs).

Source-built `msbuild_runtime` targets use the same `runtime_host` handoff. Other shared frameworks need a complete declared layout.

For source-runtime builds: export a reference tree via `msbuild_graph_output`, bind it via `msbuild_sync.inputs`, compose shared-framework producers with `msbuild_runtime_layout` (or existing host layout with `msbuild_layout`), and pass the resulting `msbuild_runtime` as `runtime_host` (no manual products archive/hash report; exercised by [JIT qualification](support.md#unchanged-jit-tests)).

## Tests

Init detects VSTest projects with `Microsoft.NET.Test.Sdk` and a direct reference to `xunit.runner.visualstudio`, `NUnit3TestAdapter` or `MSTest.TestAdapter`. The adapter must be included in the test output. The registered SDK supplies `vstest.console.dll`. For Microsoft.Testing.Platform, Init recognizes `UseMicrosoftTestingPlatformRunner`, `EnableMSTestRunner` or `xunit.v3.mtp-v2`. Include a TRX reporting extension. Use `--workspace` for repositories with only tests or multiple applications.

In `msbuild_app` and `msbuild_workspace`, pass `test_options` keyed by test project path to configure individual targets. Each value accepts test attributes such as `{"test_protocol": "vstest", "shard_count": 2}`. Supply a locked `test_runner` to override the SDK runner and `test_adapters` for adapters outside the output.

`test_protocol`: `executable` (default; `expected_exit_code` 0–255, default 0, CoreCLR often 100), `mtp` (direct execution, no separate runner), or `vstest` (`test_sdk_runner = True` or declared `test_runner` from locked packages; requires dotnet host). Implementation dep changes invalidate tests via their complete runtime layout even when the test DLL is unchanged.

Supports `data_paths`, `env`, `test_working_directory`, `test_output_dirs`, `test_settings`/`test_settings_output`, and `--test_filter` (MTP supports `test_filter_argument`). Empty selections fail unless `allow_empty_tests` is set. MTP/VSTest collect TRX and emit Bazel XML; failures, crashes, timeouts, and missing/malformed results fail. See [test attributes](../msbuild/private/test_options.bzl).

After sync, the public `msbuild_graph_binary` and `msbuild_graph_test` macros automatically use read-only Bazel runfiles for eligible split POSIX applications and executable tests. Use `native_runfiles = False` for programs that write beside their executable, for a writable working directory or for dynamic copy selection. The staged mode gives each invocation a private writable copy.

Automatic selection requires a standard framework-dependent SDK DLL with `UseAppHost=false`, a dotnet host without custom environment, and a predictable runtime layout. Bazel links declared project products and `data_paths` beside the physical entry DLL, its two manifests and any synchronized package files. The metadata action checks the SDK directory and copy index. A mismatch fails the build with instructions to use staging. Set `native_runfiles = True` to require the read-only path explicitly.

Windows, MTP, VSTest, custom hosts with environment settings and executable tests requiring output collection or nonzero exit handling retain their existing launchers. Remove `direct_executable_smoke` from older test declarations. A selected `runtime_host` still controls which runtime launches the executable.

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

An optional toolchain selects one MSBuild node for each Restore (`-m:1`), reference qualification and graph build on that platform. Independent Bazel actions can still run in parallel. The restriction leaves the SDK's static graph Restore decision independent of node count.

To try the same mode without defining a platform, use `--action_env=RULES_MSBUILD_GRAPH_SINGLE_NODE=1`. Direct ProjectSync and GraphBuild invocations accept the same environment variable. Regular executors keep their existing defaults. No change to the project files or synchronized contract is required.

## Graph caching

Bazel owns all action caching: sync preparation, Restore, graph Builds, Pack/Publish, and downstream actions. A miss executes a fresh MSBuild graph; a hit restores the action's declared products. There is no custom project cache, snapshot replay, or per-project seeding. Use partitions to narrow invalidation after edits.

Stable paths default on only on the declared qualified execution platform (portable platforms use ordinary actions). Closed bundled `Microsoft.NET.Sdk` graphs without package tasks, custom documents, or dynamic Compile globs infer a conservative Restore contract keying all declared source bytes (`preparedRestore: false` disables globally or per project; custom Restore hooks/outputs need explicit contracts). Generated prepared Restore falls back to ordinary Restore on portable platforms or with `linux_stable_paths = False`. [Cached package Restore](#cache-locked-package-restore) is a separate opt-in for ordinary builds.

When a whole graph has a prepared Restore contract and multiple roots, GraphBuild invokes each root's Restore target in order within one MSBuild invocation, as ProjectSync does. MSBuild can reuse shared dependency evaluations and target results. Each root keeps its properties, lock mode and Restore hooks. Restore covers all authored frameworks even when Build selects one. [Partition Restore](#explicit-partitions) has separate eligibility rules.

Windows builds and Sync run with the caller's permissions. Remove `windows_isolation` from BUILD files and regenerate older wrappers with `bazel run //:sync` after updating the rules pin. If Bazel rejects the old wrapper, temporarily disable the graph invocation during Sync. To prevent positional arguments from changing meaning, pass `infer_references` on `msbuild_sync` and all `app_graph` parameters following `profile_build` by name. Workloads that require filesystem isolation need a separate execution boundary.

Configure a trusted Bazel AC/CAS service:

```sh
bazel build //:graph --remote_cache=http://cache:9090 --remote_download_outputs=all
```

For read-only consumers add `--remote_upload_local_results=false` and use server-side read-only credentials where appropriate. SDK/package acquisition is separate. Cache recovery is neither remote execution nor proof of filesystem hermeticity.

### Migrating from project caches and workers

Remove `qualification_cache`, `seed_build_cache`, and `reuse_build_cache` from BUILD files and generated wrappers (`qualification_cache = True` and `seed_build_cache = True` are rejected; `reuse_build_cache` has been removed). Remove `restoreReuseInputs` and `replayOmissions` from mappings. Remove `RULES_MSBUILD_PROJECT_CACHE_*` and `RULES_MSBUILD_GRAPH_COPY_MODE` settings from action environments. Remove retired worker options and forced worker strategies, then regenerate declarations with `bazel run //:sync`. Standalone GraphBuild action invocations no longer accept a cache-directory argument: pass workspace, contract, report and optional target.

The previous per-project recovery and qualification-cache measurements are historical, not qualifications of this implementation. See [support and limits](support.md).

## Local Debug source paths and watch

`app_graph(name = "graph", debug_source_root = "/absolute/checkout")` records an explicit local source directory in Debug PDBs. Regenerate older wrappers with `bazel run //:sync`. Configure sync with `configuration = "Debug"`; every configured project must remain Debug. Compilation still reads staged declared inputs. The directory is a metadata destination, not another input root. The default remains the portable `/_/workspace` mapping.

This option supports ordinary fresh Build actions. Filesystem-isolated modes, prepared Restore and other targets are rejected. Use the physical checkout path that watch evaluates (for example, `pwd -P`). The root must be absolute and cannot contain commas, equals signs, semicolons or newlines; spaces work. Bazel action identity includes the mapping. Different checkout paths produce different PDBs. Coverage retains its portable-PDB workflow; combining coverage with this local debugging option is unqualified.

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
