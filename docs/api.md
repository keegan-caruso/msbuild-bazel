# API

Start with the [quick start](../examples/quickstart/README.md). Load BUILD rules and providers from `@rules_msbuild//msbuild:defs.bzl` and Bzlmod extensions (`dotnet`, `nuget`, `native_tools_archive`) from `@rules_msbuild//msbuild:extensions.bzl`. See [Design](design.md) for ownership and invalidation.

## Pin, update and roll back the rules

Use [v0.1.0](https://github.com/keegan-caruso/msbuild-bazel/releases/tag/v0.1.0) with Bazel **9.3.3**: extract `rules_msbuild-0.1.0-bcr.tar.gz` into an empty directory and pass both registries (or put them on a `common` line in `.bazelrc`):

```sh
bazel build --registry=file:///absolute/path/to/registry --registry=https://bcr.bazel.build //:app
```

```starlark
bazel_dep(name = "rules_msbuild", version = "0.1.0")
# Or pin a reviewed development commit:
git_override(
    module_name = "rules_msbuild",
    remote = "https://github.com/keegan-caruso/msbuild-bazel.git",
    commit = "REPLACE_WITH_FULL_REVIEWED_COMMIT",
)
```

Commit the pin and `MODULE.bazel.lock` together. [Build-time contracts](#build-time-contracts) regenerate automatically. Workspaces loading `graph.generated.bzl` need matching declarations after upgrades and rollbacks. During 0.x, patch releases keep public rule signatures and minor versions may change them. Contracts and runner protocols are revision-specific. Start a new remote cache epoch after rules, SDK or execution-image upgrades.

## Initialize an existing project

On `main` (postdates 0.1.0), register the SDK in `MODULE.bazel` (matching `global.json` if present) in a workspace with no root `BUILD` file:

```starlark
bazel_dep(name = "rules_msbuild", version = "0.0.0")
local_path_override(module_name = "rules_msbuild", path = "../msbuild-bazel")

dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
dotnet.sdk(name = "dotnet", version = "11.0.101")
use_repo(dotnet, "dotnet")
register_toolchains("@dotnet//:all")
```

```sh
bazel run @rules_msbuild//:init
# Or select specific projects and/or custom mappings:
bazel run @rules_msbuild//:init -- --project App/App.csproj --test Tests/Tests.csproj --mappings mappings.json
bazel run //:app && bazel test //:tests && bazel run //:sync -- --check
```

Init evaluates local C#, F#, and VB projects in `Release` (skipping links, hidden dirs, `bin`, `obj`, `node_modules`, `bazel-*`), auto-selects a single executable + tests or lone library, and refuses to overwrite existing declarations. With `PackageReference`, Init resolves online via your authored root `NuGet.Config` (HTTPS V3, supports `Directory.Packages.props`), writes native locks + `nuget.lock.json`, appends `nuget` to `MODULE.bazel`, and runs offline sync. Reserve the repo name `nuget`; existing locks/registrations require [explicit setup](#nuget-updates). Copy [dapper.json](../tests/graph_build/upstream/dapper.json) for a reviewed `--mappings` example. After init, you can switch to `global_json = "//:global.json"`.

### Multiple applications

```sh
bazel run @rules_msbuild//:init -- --workspace
bazel run @rules_msbuild//:init -- --solution Example.slnx
```

Emits `msbuild_workspace(name, graph, apps, libraries, tests, ...)` sharing one Build graph and one Publish graph (`bazel build //:workspace`, `bazel run //:worker`, `bazel build //:worker_publish`, `bazel test //:tests`). Project filenames map to lowercase underscore labels (`Tests` → `project_tests`). `.sln`/`.slnx` selection reads membership in `Release` only; unsupported entries fail before evaluation.

### Application shortcut

Use `msbuild_workspace` once in the root `BUILD.bazel` of a single-framework workspace (omit `load(":graph.generated.bzl", ...)` and `graph = app_graph` on the first `bazel run //:sync`):

```starlark
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_workspace")
load(":graph.generated.bzl", "app_graph")

msbuild_workspace(
    name = "app",
    graph = app_graph,
    project = "App/App.csproj",
    tests = ["Tests/Tests.csproj"],
)
```

Exposes `//:app`, `//:tests`, `//:publish` (`bazel-bin/publish.layout`), `//:sync`, `//:update`, `//:upgrade`, `//:explain`, and (with `package_lock = "@nuget//:packages"`) `//:update_packages`. Set `library = True` for a library layout, `mappings = "mappings.json"` for reviewed contracts/`compileGlobs`, and `test_options = {"Tests/Tests.csproj": {...}}` for per-test protocol/shard settings. For multiple projects, pass `apps`, `libraries`, and/or `tests` dicts instead of `project`. Use explicit rules for multi-targeting, multiple locks, or custom graph options.

### Refresh a workspace

Run `bazel run //:update` (or `-- --check`) to stage a disposable copy beside the workspace, refresh registered NuGet locks online, and rerun Sync in a private output base before publishing changes atomically (pass `--lockfile_mode=error` on the outer command for strict module locks; set `RULES_MSBUILD_BAZEL` if needed). Init stores its selection checksum in the first comment of `BUILD.bazel` so `update` refreshes discovered targets; remove that comment to take manual ownership.

### Upgrade an exact SDK pin

With `global_json = "//:global.json"` and `rollForward: "disable"`, run `bazel run //:upgrade -- --sdk 11.0.101 && bazel test //:tests`. Stages the edit, refreshes NuGet locks, runs Sync, verifies the SDK, and builds `//:graph` before writing changes. Covers downloaded SDKs only; use `@dotnet//:update` for roll-forward policies.

### Explain an incremental build

Run `bazel run //:explain` before and after a source edit (or `bazel run //:explain -- before.json after.json` to compare existing Bazel JSON execution logs without building). Reports mnemonic, target, runner, cache result, and up to 20 changed workspace inputs per action. Saves sanitized hashes under `<user-data>/rules_msbuild/explain` (`RULES_MSBUILD_EXPLAIN_DIR` overrides) and deletes temporary logs on exit. For explicit rules, declare `msbuild_explain(name = "explain", target = "//:app")`.

### Profile a build

Record a timeline and a compact execution log during the build.

```sh
bazel build //:app --profile=trace.json --execution_log_compact_file=actions.bin
```

Open `trace.json` in Perfetto or `chrome://tracing`. Look for `MSBuildSyncPrepare`, `MSBuildGraphRestore` and `MSBuildGraph`. Runtime builds also use `RuntimeSourceProjection` and `RuntimeGraphSync`. A trace shows action durations and overlap. For machine-readable cache results or `//:explain`, use `--execution_log_json_file=actions.json` in place of the compact log. Keep traces and execution logs private because they can include paths and command arguments.

## Sync

### Build-time contracts

Use `msbuild_contract` to build a single JSON contract under `bazel-bin`. Bazel runs ProjectSync as a cacheable action and passes its output directly to GraphBuild. ProjectSync emits only JSON for this mode, including scoped group contracts. No launcher or source-tree publication is involved. Use this mode for a whole graph with known source and assembly paths, as in the [quick start](../examples/quickstart/BUILD.bazel).

```starlark
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph", "msbuild_graph_binary", "msbuild_contract")

SOURCES = ["global.json", "App/App.csproj", "App/Program.cs"]
msbuild_contract(name = "contract", projects = ["App/App.csproj"], srcs = SOURCES,
             qualification = "none")
msbuild_graph(name = "graph", contract = ":contract", srcs = SOURCES)
msbuild_graph_binary(name = "app", graph = ":graph", assembly = "App/bin/Release/net11.0/App.dll")
```

Declare a complete source snapshot in the main workspace root, including any imports and configuration. For [locked packages](../examples/catalog-web/BUILD.bazel), supply the same `package_lock` to both rules and keep the default offline package evaluation. Bazel cannot load an action-produced macro during analysis. Use explicit sync for generated project selectors, split outputs or partition plans.

For a reviewed package-free C# graph, `qualification = "membership"` makes Sync depend on Compile file paths. Pass the full source list to Build. Use this mode with `Microsoft.NET.Sdk` projects that use literal properties, ordinary project references and default C# globs or literal `Compile` items. ProjectSync rejects authored imports, custom targets, property expressions, mappings and any C# files used outside `Compile`. Additions and removals rerun contract preparation. Body edits rerun Build with the current source bytes, including its in-action Restore. Other configurations use content inputs for Sync by default.

### Scoped project groups

For a standard SDK-style C# graph, declare group ownership and direct dependencies in the root BUILD file. A group can own several projects on one target framework. Each group has a cacheable Sync action over its authored sources and declared dependency closure.

```starlark
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph", "msbuild_project_group", "msbuild_contract")

COMMON = ["global.json", "Directory.Build.props"]

msbuild_project_group(
    name = "library",
    projects = ["Library/Library.csproj"],
    framework = "net11.0",
    srcs = glob(["Library/*.cs", "Library/*.csproj"]),
    shared_srcs = COMMON,
)

msbuild_project_group(
    name = "application",
    projects = ["App/App.csproj"],
    framework = "net11.0",
    srcs = glob(["App/*.cs", "App/*.csproj"]),
    shared_srcs = COMMON,
    deps = [":library"],
    executable_projects = ["App/App.csproj"],
)

msbuild_contract(name = "contract", group = ":application", qualification = "none")
msbuild_graph(name = "graph", contract = ":contract", cache_restore = True)
```

Build `//:contract` for the application contract, or pass `--output_groups=group_contract_library` to request the library's contract from the same Sync target. Add `--output_groups=+group_contracts` to a build of `//:contract` to request every reachable group's contract. On `msbuild_graph`, omit `group` to build the Sync root group or set `group = ":library"` to select another reachable group directly. The actions share the Sync configuration, SDK and mappings. With [Compile membership mode](#build-time-contracts), a C# body edit leaves the contracts reusable.

Declare every project's authored inputs, including imports and shared configuration, in its group's `srcs` or `shared_srcs`. List each direct cross-group reference in `deps`. A dependency can be inactive for a given MSBuild configuration. Bazel rejects dependency cycles, and Sync rejects undeclared evaluated edges, inputs and conflicting project configurations. Sync uses the same global properties for every group in a closure, including properties from the selected mappings.

For offline qualification, include each project's native `packages.lock.json` in its group sources and supply the closed package inventory. On POSIX, ProjectSync automatically uses [reference inference](#reference-inference) for eligible groups with reviewed reference boundaries. Other supported groups qualify with a private Build of their declared closure, using the current source bytes. For example, a source generator referenced across groups needs a dependency on its owning group. Its consumers qualify with the generator's implementation.

```starlark
msbuild_contract(name = "qualified", group = ":application", package_lock = "@nuget//:packages", mappings = "mappings.json")
msbuild_contract(name = "strict_inference", group = ":application", package_lock = "@nuget//:packages", mappings = "mappings.json",
             qualification = "inferred")
```

The first target keys on source contents to support private compilation when needed. The second keys on Compile membership and requires every requested group's closure to pass the inference checks. If a dependency is inactive, its declared `.cs` files can fall outside the evaluated Compile set and cause strict inference to reject the closure. Leave `qualification` unset for automatic qualification in this case. A native lock or source edit affects the owning group's action and the actions that include it. The SDK, mappings, package inventory, and Sync-level producer and tool bindings are shared inputs for all group actions under a Sync target. Use separate Sync roots for disconnected graphs with separate inventories or bindings.

A package-free closure under a shared inventory can use the same inference and portable Restore. Declare a native lock for every project in the closure. Sync checks that offline Restore resolves no packages for those projects.

Group metadata expects standard SDK output paths under `bin/<configuration>/<framework>/`. Use `assembly_names` to declare a different assembly basename. The scoped mode supports explicit imports and reference paths. Use whole-graph Sync for multi-targeting, per-entry global properties, or authored imports and references that depend on filesystem probes or wildcards.

The selected group supplies Build with the authored source closure and package inventory used by Sync. With `cache_restore = True`, Bazel caches a separate offline Restore for that closure on supported POSIX execution platforms. Declare project locks and imported configuration in each affected group. Use separate Sync package inventories for independently changing closures. Reviewed Compile-only membership allows reuse across source body edits. Windows and projects or packages with unsupported Restore logic run Restore inside Build.

#### Compile and run groups

Select each group's contract and pass the matching direct group builds through `external_projects`. The group declarations supply the source closures, configurations and standard assembly paths. Build stages each dependency's reference assembly. A runtime layout uses each producer's implementation DLL and PDB.

```starlark
load("@rules_msbuild//msbuild:defs.bzl",
     "msbuild_graph", "msbuild_graph_binary", "msbuild_graph_layout",
     "msbuild_project_group", "msbuild_contract")

msbuild_project_group(
    name = "core",
    projects = ["Core/Core.csproj"],
    srcs = glob(["Core/*.cs", "Core/*.csproj"]),
    framework = "net11.0",
)
msbuild_project_group(
    name = "library",
    projects = ["Library/Library.csproj"],
    srcs = glob(["Library/*.cs", "Library/*.csproj"]),
    framework = "net11.0",
    deps = [":core"],
)
msbuild_project_group(
    name = "application",
    projects = ["App/App.csproj"],
    srcs = glob(["App/*.cs", "App/*.csproj"]),
    framework = "net11.0",
    executable_projects = ["App/App.csproj"],
    deps = [":library"],
)

msbuild_contract(name = "sync", group = ":application", qualification = "membership")

msbuild_graph(name = "core_build", contract = ":sync", group = ":core", split_outputs = True)
msbuild_graph(name = "library_build", contract = ":sync", group = ":library", split_outputs = True,
              external_projects = [":core_build"])
msbuild_graph(name = "app_build", contract = ":sync", group = ":application", split_outputs = True,
              external_projects = [":library_build"])

msbuild_graph_binary(name = "app", graph = ":app_build", project = "App/App.csproj")
msbuild_graph_layout(name = "layout", graph = ":app_build", project = "App/App.csproj")
```

With matching ProjectReference items from App to Library and Library to Core, run `bazel run //:app`. `bazel build //:layout` stages the runtime files under `bazel-bin/layout.layout`. The application's logical assembly path is `App/bin/Release/net11.0/App.dll`. To add a project to an existing group, list its project path and sources there. To add a new group, declare its Build target referencing `contract = ":sync", group = ":<name>"`, add the group to the consuming group's `deps`, and add its Build target to the consumer's `external_projects`.

A group declaration validates its own projects and authored paths. Build its Sync target to check ownership across all reachable groups. Building a standalone declaration writes a plan without performing the cross-group check.

For a locked SDK graph, pass the package lock to Sync and enable `cache_restore = True` on each selected Build. The Build rules use the lock and closure from the selectors. Locked split dependencies require qualified partition references.

Split groups support ordinary Build with standard SDK reference assemblies, portable PDBs and distinct assembly names throughout the declared closure. Bazel can schedule a declared dependency even when an evaluated condition disables its reference. The runtime layout includes only copies selected by that Build. Use the whole-graph path for Pack, Publish, custom outputs or implementation dependencies such as analyzer project references.

The experimental `output_layouts` option on a split grouped Build chooses which owned projects publish complete output directories. Selection works for applications and libraries, including locked groups. It does not change compilation or the individual implementation DLLs, reference assemblies, portable PDBs and reference metadata shared with other groups.

| `output_layouts` | Published directories |
| --- | --- |
| Omitted | Every owned project's complete directory (the default) |
| `[]` | No complete project directories |
| `["App/App.csproj", "Library/Library.csproj"]` | Only the named owned projects' complete directories |

Set `output_layouts = []` on assembly-only producer groups. Otherwise, list the owned project paths needed for application layouts or directory exports. Paths are relative to the workspace and must identify owned projects exactly once. Unknown paths, dependency projects owned by another group, duplicates and use outside a split grouped Build fail analysis. Group roots do not imply output layout selection. `msbuild_graph_output(path = ...)` can export files and nested directories inside a retained layout, including runtime metadata and conditional copy-local files. A consumer that needs an omitted layout must request that project's layout from its producer. Exact paths to individual implementation DLLs, reference assemblies and PDBs remain available outside retained layouts. Partial publication has no complete workspace output. Other paths outside retained layouts require selecting every owned project or omitting `output_layouts`.

### Explicit workspace sync

```starlark
msbuild_sync(name = "sync", projects = ["App/App.csproj"])
```

Run `bazel run //:sync` to publish `graph.generated.json` and `graph.generated.bzl` (`app_graph`). This mode requires both files in the workspace before a BUILD file can load and use the macro. To build directly from a clean checkout without storing these files, use [build-time contracts](#build-time-contracts).

`bazel run //:sync -- --check` rejects stale declarations and reports up to 10 added or removed inputs. Body edits build without resync. Project, import, package, configuration or explicit source-list changes require resync.

| Attribute | Use |
| --- | --- |
| `projects` | Workspace-relative `.csproj`/`.vbproj`/`.fsproj`/`.ilproj`/Traversal/NoTargets `.proj` paths, or one `.sln`/`.slnx` |
| `srcs` | Complete authored workspace snapshot making preparation a cacheable `MSBuildSyncPrepare` action |
| `group` | Root project group on `msbuild_contract`. Supplies projects and sources |
| `configuration`, `framework` | Default `Release`; optional entry target framework |
| `inputs`, `build_inputs` | Single-file or directory-tree producer labels mapped to workspace paths (`build_inputs` supplies empty placeholders to Restore and real bytes to Build; requires `preparedRestore`) |
| `package_lock`, `package_locks` | Closed NuGet inventories (including package SDKs: Traversal, NoTargets, IL, Arcade) |
| `qualification` | Evaluation and compiler checks as described below |
| `package_inputs` | Extra files read by reviewed package tasks |
| `bindings`, `mappings` | Complete tool layouts bound to MSBuild properties; reviewed JSON contracts |

Both Sync rules accept one `qualification` mode. The default is `"auto"` for contracts and for publishers with a package inventory or `srcs`. Other publishers default to `"none"`.

| Mode | What ProjectSync does |
| --- | --- |
| `"none"` | Evaluate projects without offline Restore or compiler qualification |
| `"restore"` | Run offline Restore without selecting compiler references |
| `"auto"` | Run offline Restore and qualify references using a private Build or eligible group inference |
| `"inferred"` | Require [reference inference](#reference-inference) with a default lock and declared sources on POSIX |
| `"membership"` | Key [package-free C# contracts](#build-time-contracts) on source paths, without Restore. Only available on `msbuild_contract` |

When upgrading, replace `msbuild_sync(contract_only = True)` with `msbuild_contract`. Use `"none"` for `package_build = False`, `"restore"` for offline Restore with `resolve_references = False`, and `"auto"` for full qualification. Use `"inferred"` for `infer_references` and `"membership"` for `compile_membership`. Remove the retired qualification and seeding cache options.

**Solutions & globs:** One `.sln`/`.slnx` per target preserves config mappings, exclusions, and solution-only deps (`.slnf` and custom solution hooks unsupported). Flat C# globs stay membership-checked; to add/remove `.cs` files without resync, declare reviewed `compileGlobs` (`*.cs`, `**/*.cs`, `dir/*.cs`, `dir/**/*.cs`) in `mappings.json` (Compile-only; excludes `bin`, `obj`, `bazel-*`, hidden dirs; no symlinks, generated inputs, or nested Bazel packages; root projects need `NuGet.Config` and must exclude `bazel-*/**/*.cs`). Assembly `Reference` items must resolve inside the SDK, restored packages, or declared `inputs`.

### Compiler selections

Closed sync (`package_lock` or complete `srcs`) runs offline Restore and private Build to capture SDK-selected compiler DLLs and runtime copy sources at supported C# boundaries. Declare complete `srcs` (excluding generated declarations and `bin`/`obj`) in the root package to cache preparation in Bazel:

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

The cached workspace publisher accepts only `--check` on the launcher. Change other settings in the target. Complete inventories exclude unselected compiler edges from invalidation while `GraphBuild` verifies `ReferencePathWithRefAssemblies`.

### Pack and Publish outputs

Sync records exact SDK `PackOutputFiles` (`.nupkg`/symbols) and external `PublishDirectory` trees per target. Run `app_graph(name = "package", target = "Pack")` or `app_graph(name = "publish", target = "Publish")` and export with `msbuild_graph_output(name = "pkg", graph = ":package", path = "Library/bin/Release/Library.1.0.0.nupkg")`. Custom nuspecs or target-time package names require explicit Pack `outputFiles` in mappings.

### Mappings

Supports `projectDefaults` (graph-wide `properties` go here), `projects` (by path), `frameworkOverrides`, and root `entryProperties`. Unknown fields, unsafe paths, and stale document digests fail.

| Contract fields | Purpose |
| --- | --- |
| `documents`, `inputItems`, `evaluationItems` | Attested custom target/task files and extra reads |
| `inputDirectories`, `temporaryDirectories`, `outputFiles` | Input trees, private scratch, explicit owned products |
| `preparedRestore`, `restoreInputs`, `restoreOutputs` | Separate Restore contract (inferred for closed standard SDK projects, or explicit) |
| `referenceBoundary`, `implementationDependencies` | Qualified compiler boundary; conservative task/tool edges |
| `compilerReference`, `compilerReferences`, `compilerReferencesComplete` | Producer artifact, consumer selections, complete-inventory assertion |
| `dependencyCopies`, `compileGlobs` | Expected copy-local mapping; reviewed dynamic C# Compile globs |

### NuGet updates

```starlark
# BUILD.bazel
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_nuget_update")
msbuild_nuget_update(name = "update_packages", projects = ["App/App.csproj"])
```

```starlark
# MODULE.bazel (after first `bazel run //:update_packages`)
nuget = use_extension("@rules_msbuild//msbuild:extensions.bzl", "nuget")
nuget.lock(name = "nuget", lockfile = "//:nuget.lock.json", extract = {"iced_assets": "Iced/1.17.0"})
use_repo(nuget, "nuget", "iced_assets")
```

`bazel run //:update_packages` resolves online in an isolated disposable copy using your root `NuGet.Config` hierarchy (isolating user/machine settings), writes native project locks (`packages.lock.json` or `packages.PROJECT.lock.json`) and `nuget.lock.json`, and supports `-- --check`, `-- --http-cache`, `-- --no-http-cache`, and `-- --distdir`. Wire `package_lock = "@nuget//:packages"` into `msbuild_sync` (`@nuget//:archives` exposes `.nupkg` files; optional `extract` exposes raw ZIP contents via `http_archive`).

The updater validates each archive’s nuspec identity, normalized version and entry paths before writing a version 2 inventory. Bazel verifies the pinned SHA-512 when fetching the corresponding HTTP files. Sync and Build can then use those archives directly. Generate this file with the updater and review it alongside the project locks. Version 1 inventories retain build-time validation until refreshed. Local and generated packages still validate during extraction.

Requirements: unambiguous root config, public HTTPS V3 feeds, no source symlinks; authenticated feeds, custom lock paths, and workloads are unqualified. Traversal, NoTargets, IL, and Arcade SDKs resolve from `global.json` `msbuild-sdks` or inline versions. `.editorconfig`/`.globalconfig` files up to workspace root are tracked automatically. For custom tasks/analyzers, bind complete layouts via `msbuild_graph_layout` → `msbuild_tool(..., property_name = ...)` and pass `bindings = [...]` to sync and graph.

For custom Starlark consumers, `MSBuildPackageInfo.rows` is a depset of records with `id`, `version`, `directory` and `archive` fields. The last two hold Bazel `File` values. Lock and inventory targets check for conflicting packages when selecting the closure. `MSBuildPackageLockInfo.rows` remains a list of dictionaries with the directory path and the paired `file` and `archive` artifacts. Multiple versions are valid across independent roots only when the lock allows them.

### Experimental C++/CLI dependencies

For trusted WPF graphs with a managed entry, map each workspace-relative `.vcxproj` in `cppCliHelpers` to its generated `project` under `obj`, `sha256`, `targetFramework` and `runtimeIdentifier`. The helper path below `IntermediateOutputPath` selects the Restore target. Replace `NAME` with the project name.

| Generated project | Evaluated owner |
| --- | --- |
| `CppCliSupport/CppClrSupport_NAME.csproj` | NetCore dynamic library with `RestoreProjectStyle=Unknown` and `ManagedCxx` true or unset |
| `CppSupport/CppSupport_NAME.csproj` | External x64 static or dynamic library with `CLRSupport=false`, `ManagedCxx=false` and `RestoreProjectStyle` empty or `Unknown` |

Use `RestoreProjectStyle=Unknown` on native owners when NuGet would otherwise restore the owner directly. A project restored both directly and through a helper is ambiguous and fails validation.

The updater runs `CppCliHelper` or `CppHelper` before verifying the digest. Commit `packages.PROJECT.lock.json`, dedicate the helper and assets directories to that project, and reuse the mappings for Sync with `qualification = "auto"`. Only whole-graph `Build` supports these helpers.

NuGet's reference walk can run native `InitialTargets` even with `RestoreProjectStyle=Unknown`. For graphs with mapped helpers, Restore subprocesses expose `$(_BazelCppRestore)` as `true`. The desktop host sets it for standalone helper Restore requests (`CppHelper` and `CppCliHelper`), not `Build`. Gate reviewed build-only generators on the native owner and this marker. Declare any restore-only imports as inputs. Build clears the inherited marker and still requires empty output directories apart from verified helper files.

Bind complete tool layouts using these entry files. MSBuild receives the directory above each suffix.

| Property | Entry relative to root |
| --- | --- |
| `VCTargetsPath` | `Microsoft.Cpp.Default.props` |
| `PbtDir` (net472 publish) | `PresentationBuildTasks.dll` |
| `VSInstallDir` (MSVC 14, x64) | `VC/Auxiliary/Build/Microsoft.VCToolsVersion.default.txt` |
| `WindowsSdkDir`, `Windows10SdkPath`, `UniversalCRTSdkDir` | `DesignTime/CommonConfiguration/Neutral/ucrt.props` |

For WPF targets that use `fxc.exe` or `tracewpp.exe`, bind `Windows10SdkPath` explicitly. It can reuse the `WindowsSdkDir` tool with a separate binding label. Each property stages its own copy of the layout.

For a single-entry Windows x64 graph without temporary directories, bind `DesktopGraphHost` to `MSBuild/Current/Bin/amd64/DesktopGraphHost.exe` to run the helper and Build under desktop MSBuild. Run [build.ps1](../tools/DesktopGraphHost/build.ps1) on a private layout with Roslyn, SDK resolvers, Common props and targets, and the Framework XAML, ServiceModel and Workflow targets under `MSBuild/Framework`. Bind `IjwHostSourcePath` to `ijwhost.dll` with its import library alongside. Omit `vctip.exe` from the staged compiler layout to prevent file locks during cleanup.

## Build and artifacts

| Rule | Use |
| --- | --- |
| `msbuild_graph` | Graph actions (`Build`, `Pack`, `Publish`, `DesignTimeBuild`) |
| `msbuild_graph_binary`, `msbuild_graph_test` | Run or test a `project` (add `framework` if multi-targeted) |
| `msbuild_graph_layout`, `msbuild_graph_output` | Export one layout (`project`), merge configured layouts (`projects`), or export an owned file/tree |
| `msbuild_runtime_layout`, `msbuild_layout`, `msbuild_runtime` | Compose shared frameworks/provenance and declare execution hosts |
| `msbuild_tool` | Bind complete task/native-tool layouts to MSBuild properties |
| `msbuild_nuget_package`, `msbuild_package_lock` | Validate/extract acquired or Pack-produced packages and inventories |

Default `Build`/`Pack`/`Publish` outputs live under `bazel-bin/NAME.graph/workspace` (`MSBuildGraphInfo.directory`). Output groups: `+diagnostics` (`report.json` and, with `debug_binlog = True`, `report.binlog`), `+intermediates` (with `retain_intermediates = True`, exportable via `msbuild_graph_output(..., intermediate = True)`), `+runner` (exec-configured runner), and `+workspace` (on split graphs).

The default JSON report includes graph structure, restore flags and compiler task counts. Use `debug_binlog = True` only to inspect MSBuild events for Build, Pack or Publish. Binary logs vary across builds and can contain sensitive information. After upgrading, regenerate any checked-in `graph.generated.bzl` with Sync and remove old profiling arguments from callers.

ProjectSync and GraphBuild set `Deterministic=true`. Omit `Deterministic` from graph and entry property overrides. Direct and staged graph actions use UTC and `C.UTF-8`. Ordinary staged builds evaluate under a private `.stage/workspace` in the action output directory.

For `target = "Pack"`, the runner sets `DeterministicTimestamp=1980-01-01T00:00:00Z` after Restore. The SDK's NuGet targets stamp the archive entries when creating the package. Custom packaging and signing steps control their own output.

Custom consumers of `MSBuildGraphInfo.coverage_sources` receive a preorder depset of `(logical path, File)` pairs. Forward it unchanged until a coverage report needs a path map. The first pair for a path takes precedence, including local overrides.

**Design-time editor export:** `app_graph(name = "editor", target = "DesignTimeBuild")` writes compiler inputs for single-framework C# projects to `bazel-bin/editor.graph/report.json` (expand `{workspace}` / `{sdk}`). See [examples/graph-editor/README.md](../examples/graph-editor/README.md) and [support](support.md#graph-editor-snapshots).

**Batch layouts and source runtimes:**

```starlark
msbuild_graph_layout(
    name = "application_layout",
    graph = ":build",
    projects = {"App/App.csproj|net10.0": ".", "Tools/Tool.csproj|net10.0": "tools"},
)
msbuild_runtime_layout(
    name = "runtime_layout",
    graph = ":build",
    projects = ["CoreLib/CoreLib.csproj|net10.0"],
    native = {":coreclr": "shared/Microsoft.NETCore.App/10.0.0/libcoreclr.so"},
    version = "10.0.0",
    target_framework = "net10.0",
    target_framework_moniker = ".NETCoreApp,Version=v10.0",
    runtime_identifier = "linux-arm64",
)
```

Handwritten graphs pass `contract`, `srcs`, and `project_outputs` (`project|framework → [dir, assembly, output_type]`). See [msbuild/graph.bzl](../msbuild/graph.bzl).

### Graph environment and properties

Set `env` and `args` on `msbuild_graph` or a newly synchronized `app_graph`. Both accept `select()`. Graph Build and Restore actions use the same settings, including generated partitions. These settings do not change Sync, launcher arguments or the test environment.

```starlark
msbuild_graph(
    name = "graph",
    contract = ":contract",
    srcs = SOURCES,
    env = {"DOTNET_PROCESSOR_COUNT": "2"},
    args = select({"//conditions:default": ["-p:BuildLabel=local"]}),
)
```

Repeat either flag to supply more entries. Bazel passes each value as one string, including commas, spaces and additional equals signs. Flags follow target settings, and the last value for a name wins.

```sh
bazelisk build //:graph \
    --@rules_msbuild//msbuild:env=DOTNET_PROCESSOR_COUNT=1 \
    --@rules_msbuild//msbuild:env=NUGET_XMLDOC_MODE=skip \
    '--@rules_msbuild//msbuild:args=-p:BuildLabel=local check'
```

Use `NAME=value` for environment entries. Keep the same casing for each name. The rules reserve the SDK, profile, path, locale, Restore and deterministic build settings they control. The two environment flags above replace `dotnet_processor_count` and `nuget_xmldoc_mode` and apply to all graph actions in the invocation.

GraphBuild uses the MSBuild graph API. It accepts one global property per argument (`-p:Name=value`, `/p:`, `-property:` or `/property:`). Other switches and overrides of runner-owned properties, tool bindings or synchronized configuration are rejected. Keep properties that change project selection, inputs or output layout in the Sync mappings and regenerate the contract. Values enter Bazel action keys and may appear in logs. Keep secrets out of both settings.

### Configured assembly outputs

Set `app_graph(name = "graph", split_outputs = True)` (Build only, unique non-nested output dirs) to publish implementation DLLs, SDK reference assemblies, and PDBs as individual files under `files/`, remaining dir contents under `extras/`, deduplicated copy-local indexes under `copies/`, and other products under `other/`. Export individual files with zero extraction via `msbuild_graph_output(name = "lib_ref", graph = ":graph", project = "Library/Library.csproj", framework = "net11.0", artifact = "reference")` (`implementation`, `reference`, or `symbols`), or use `path` for a symlinked `bazel-bin/NAME/BASENAME` path.

### External project dependencies

Use [scoped project groups](#scoped-project-groups) with `external_projects` for separate graph targets, or [partitions](#explicit-partitions) on a generated `app_graph`. These replace manual `entry_projects` selection. Regenerate checked-in macros after upgrading.

Producers supply reference assemblies to compilation and implementations/symbols to runtime layouts, so body edits preserving reference bytes skip downstream recompilation. Requires matching contract and SDK; ineligible for solutions, multi-targeting, packages (unless using locked partitions), analyzer refs, or `retain_intermediates`.

### Explicit partitions

Keep one `:graph` target while splitting compilation into `NAME__GROUP` actions (enables `split_outputs` automatically):

```starlark
app_graph(
    name = "graph",
    partitions = {"library": ["Library/Library.csproj"], "apps": ["App/App.csproj", "Tests/Tests.csproj"]},
)
```

Use `cache_restore = True` for both package-free and locked partitions. It replaces `share_restore`. Assign every synchronized project exactly once; Bazel rejects group cycles during analysis. Grouping changes need no resync.

- **`cache_restore = True`:** Caches portable offline Restore across source edits for plain POSIX package-free graphs (independent groups restore separately; dependent groups share one Restore with per-project `obj` trees). Eligible uniform graphs run owned-only loads (`ownedOnly` in `report.json`).
- **Transitive reference pruning:** With `DisableTransitiveProjectReferences=true` and eligible single-consumer closures, producers emit `references/*.json` and consumers report private indirect DLLs via `unused_inputs_list` so body/private API edits only refresh runtime layouts.
- **Static/batch Restore:** Per-group Restore uses NuGet static graph evaluation on plain single-entry closures of ≥32 projects (opt out via `RestoreUseStaticGraphEvaluation = "false"` in `projectDefaults.properties`) or single-walk batch Restore on multi-root POSIX selections.

### Direct sandbox inputs

Partitions stage inputs by default so Bazel can schedule them remotely. On a local macOS ARM64 or Linux ARM64/x64 executor, pass `--@rules_msbuild//msbuild:sandbox_inputs=true` to enable direct sandbox reads for eligible synchronized partitions with `cache_restore = True`. Set `sandbox_inputs = True` on an individual graph to require direct local execution or `False` to force staging even when the flag is enabled.

Direct execution requires a local symlink sandbox, disjoint project folders (including siblings such as `src/App` and `src/Lib`) and standard `bin`/`obj` directories. Custom targets, remote execution and Windows remain outside its scope. For package-free partitions with `cache_restore = True`, `input_paths` can map a generated `.cs` file to a synchronized compiler input that is neither shared nor used as a definition. The runner creates verified links at mapped paths and groups boundary files when the SDK needs adjacent assemblies. Partitions still exclude directory mappings, authored file remaps and remapped project definitions.

The runner verifies input links and post-build digests. It uses one MSBuild node (1 CPU / 1 GiB estimate) and honors `--@rules_msbuild//msbuild:env=DOTNET_PROCESSOR_COUNT=1`.

### Automatic and planned partitions

Set `app_graph(name = "graph", partitions = "auto")` to use ProjectSync's planned groups (plain C# Build; falls back to whole graph with split outputs when small/ineligible). Inspect with `ProjectSync --partition-report`.

<a id="planning-partitions"></a>
Configure defaults in `mappings.json` under `partitioning`: `parallelism` (2, 1–128), `maxPartitions` (64, 1–128), `maxProjectsPerPartition` (64, 1–4,096), `pinnedGroups` (names outside `auto_`), and optional version-1 `profile` (`graphId`, `setupCost`, `externalCost`, per-project `compileCost`/`bodyEdits`/`apiEdits`). Unpinned graphs under 32 projects stay whole unless profiled; splits must stay within 5% estimated clean cost.

### Prepare Restore for a whole graph

Set `projectDefaults.preparedRestore` to `true` in the Sync mappings and regenerate `app_graph`. The generated graph declares the matching Restore action and passes its outputs to Build. Include every file that Restore reads, even if the compiler also reads it. Use `cache_restore` for locked partitions instead.

When upgrading, remove the old `linux_stable_paths` argument from BUILD files and regenerate checked-in `graph.generated.bzl` files with [Sync](#sync). Linux graph actions use Bazel’s sandbox. SDK and native runtime producers retain their own toolchain requirements.

### Cache locked package Restore

For plain POSIX single-config C# graphs with a package lock, set `app_graph(name = "app", cache_restore = True)` to run offline Restore once in `//:app_restore`. Restore sees empty `.cs` placeholders—only opt in if Restore/package targets never read Compile file contents (declare exceptions in `package_inputs`). Plain managed libraries project only selected `lib`/`ref` payloads and symlink read-only files into Build (pass `--@rules_msbuild//msbuild:env=NUGET_XMLDOC_MODE=skip` on locked partitions to omit package XML docs; set `GeneratePathProperty="true"` if a project needs the full package tree).

For partitioned Restore with per-project package lists, give each project a separate `obj` tree. Trees cannot nest or overlap the reserved `.nuget` and `managed-libraries` paths. Bazel checks these paths case-insensitively during analysis.

#### Reference inference

Set `qualification = "inferred"` on `msbuild_sync` or `msbuild_contract` with complete `srcs` or a declared `group`, a default `package_lock`, and `projectDefaults.referenceBoundary = true`. Sync keys `.cs` inputs on their paths. Build still compiles their contents and verifies the selected project references.

- For entry projects with no project references, include each native NuGet lock. Sync runs the SDK's compiler-reference resolution and copy-local targets. Package copy destinations are checked against their restored bytes.
- For graphs with project references, set `DisableTransitiveProjectReferences = "true"` in the project or mapping properties. Eligible graphs use a single target framework. Single-entry graphs can also set `RestoreUseStaticGraphEvaluation = "true"` in mapping properties.

Both modes require standard C# SDK projects and plain managed NuGet libraries. `Directory.Build.props` can supply unconditional literal settings for `OutputType`, `TargetFramework`, `UseAppHost`, `Nullable`, `ImplicitUsings`, `DisableTransitiveProjectReferences`, `LangVersion`, `NoWarn`, and `TreatWarningsAsErrors`. Use `qualification = "auto"` to use full qualification for supported configurations with custom targets or package build assets.

#### Partitioning a locked graph

After [reference inference](#reference-inference), eligible graphs with a nonempty plan default to planned partitions + portable `cache_restore` with staged inputs on plain `app_graph(name = "app")`. Pass `partitions = None` or `cache_restore = False` to override. All packages must qualify for the reduced library layout.

## SDKs

```starlark
dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
dotnet.sdk(name = "dotnet", global_json = "//:global.json")  # or version = "11.0.101"
use_repo(dotnet, "dotnet")
register_toolchains("@dotnet//:all")
```

Bazel records the selected SDK versions, URLs and integrity values in `MODULE.bazel.lock`. Commit this file and set `--lockfile_mode=error` in CI. Strict mode permits reuse of recorded selections and rejects new facts. Resolving an unrecorded version can still contact the metadata server. Only downloaded SDKs with a bundled runtime declared in the root module expose the update command. `global_json` supports `disable`, `patch` (default), `latestPatch`, `latestFeature`, and `allowPrerelease` against published releases. Refresh roll-forward pins with `bazel run @dotnet//:update -- --nuget-update //:update_packages --sync //:sync`. `platforms` defaults to Linux/macOS ARM64/x64; add `"win-x64"` or `"win-arm64"` for Windows. Optional `metadata_urls` sets `releases.json` mirrors. See [qualified SDKs](support.md#qualified-sdks).

### Check the local build environment

Run `bazel run @dotnet//:doctor` (or `-- --storage` for a read-only `external`/`execroot`/`sandbox` disk breakdown) without building the SDK. The command checks host platform, versions, free space and rc cache flags. Source selections also check Debian 13 ARM64, the required commands and the SHA-256 of the [worker manifest](../CONTRIBUTING.md#linux-on-apple-silicon). A matching manifest identifies the expected package lock. It does not verify every installed file. Forward Bazel startup options after `--`.

### Choose the SDK and application runtime

Source producers require an execution platform with the Debian worker constraint. In a workspace running on the [Debian image](support.md#debian-13-arm64-worker-image), add this to `MODULE.bazel` as the source examples do.

```starlark
register_execution_platforms("@rules_msbuild//msbuild/source_native:source_build_platform")
```

All three platforms in `@rules_msbuild//msbuild/source_native` advertise Linux ARM64 and two [execution properties](https://bazel.build/reference/be/platforms#platform.exec_properties). Route by `rules-msbuild-worker` (the image target in `//containers`) and `rules-msbuild-lock` (SHA-256 of the shared package lock). Each tier includes the constraints of the preceding tiers.

| Platform | Worker | Added capability in `@rules_msbuild//msbuild` |
| --- | --- | --- |
| `managed_graph_platform` | `managed_graph_worker` | `debian13_managed_graph` |
| `native_runtime_platform` | `native_runtime_worker` | `debian13_native_runtime` |
| `source_build_platform` | `source_build_worker` | `debian13_source_build` |

Register smaller tiers first when available. Downloaded SDK actions can still use ordinary compatible execution platforms. Native runtime compilation requires at least the native tier. SDK preparation and production require the source tier. Registration declares an available worker. It does not start a container or configure an executor. For custom routing, register your own platform with the same constraints and the properties your scheduler requires.

With exact SDK `11.0.101`, `dotnet.sdk` can select the following compiler and runtime combinations while keeping `use_repo(dotnet, "dotnet")` and `register_toolchains("@dotnet//:all")`. Standalone runtime and source SDK actions share the [Debian 13 ARM64 worker](support.md#debian-13-arm64-worker-image).

| Options on `dotnet.sdk` | Compiler | App runtime & packs |
| --- | --- | --- |
| Default | Verified download | Bundled |
| `source = True` | [Full VMR](#build-sdk-110101-from-source) | Bundled |
| `source = True, components = True` | [Component SDK](#cache-sdk-components-separately) | Bundled |
| `runtime = "standalone"` | Pinned download | Standalone CoreCLR ([packs](../examples/runtime-packs/README.md)) |
| `source = True, runtime = "standalone"` | Full VMR or component SDK with `components = True` | Standalone CoreCLR |

Standalone selection reserves the `_standalone` suffix and, with a source compiler, `_compiler`. Use `@dotnet//:runtime` for the app runtime.

For source builds, replace the former source-specific tags with `dotnet.sdk` or `dotnet.runtime` and add `source = True`. If you already used `dotnet.sdk(source = True)`, add `components = True` to retain the split build. Source builds and standalone SDK selections default to Linux ARM64 and use exact pins. Omit `metadata_urls` and use the pinned version even with `global_json`.

### Build SDK 11.0.101 from source

```starlark
dotnet.sdk(source = True, name = "dotnet", version = "11.0.101", platforms = ["linux-arm64"])
```

Use the [Debian 13 ARM64 worker](support.md#debian-13-arm64-worker-image) with an isolated, disk-backed temporary directory at a consistent absolute path for each [VMR action](design.md#source-built-sdk-and-runtime-boundaries). Bazel downloads SDK 10.0.405 for the ArtifactTools controller. The VMR uses bootstrap SDK 11.0.100 to build SDK 11.0.101. Reserves `_controller` and `_inputs` suffixes. Exposes `@dotnet//:layout`, `@dotnet//:dotnet`, and optional `@dotnet//:archive` (see [source-sdk-app](../examples/source-sdk-app/README.md)).

ArtifactTools writes the optional SDK archive from the layout and `sdk.modes` (path, octal mode, relative link target, entry type). This preserves installer permissions, empty directories and links when Bazel stages or restores the inputs. Runtime archives instead follow input links and remove all write bits. The compressed bytes differ from earlier shell-generated tarballs. Refresh checksums before consuming newly built archives.

#### Cache SDK components separately

Set `components = True` on a source SDK to split the VMR build into `SourceSdkComponentRuntime`, `SourceSdkComponentCompiler`, and `SourceSdkAssemble`. Add `split_fsharp = True` to build `SourceSdkComponentFsharp` in parallel with the other compiler repos. Request `--output_groups=components` to stop before SDK assembly, or `--output_groups=+profile` for all stage reports. Each tar contains a sorted `repositories.txt` of completed repositories. The `evidence` group exports the final report. The build sends timings, repository events and SDK information to stderr.

### Standalone CoreCLR runtime

```starlark
dotnet.runtime(source = True, name = "app_runtime", version = "10.0.16", kind = "coreclr", platforms = ["linux-arm64"])
use_repo(dotnet, "app_runtime")
```

Set `runtime_host = "@app_runtime//:runtime"` on binaries and tests. Version `10.0.16` defaults to `coreclr`. Version `11.0.1` requires explicit `kind = "coreclr"`. The repository exposes `:native_products`, `:runtime`, `:runtime_package`, `:package_test`, and (on 11.0.1) `:targeting_packs`, `:runtime_packs`, `:apphost_packs`, and `:pack_sdk_registered` ([runtime-packs](../examples/runtime-packs/README.md)). Reserves `_bootstrap`, `_native` and `_packages`. Use the [Debian 13 ARM64 worker](support.md#debian-13-arm64-worker-image). Each native action checks the worker manifest against its declared SHA-256 input before extracting the source.

Bazel runs ProjectSync with SDK 11.0.101 to [generate the runtime contract](design.md#standalone-runtime-graphs). For runtime 10.0.16, the repository supplies the matching .NET and ASP.NET Core targeting packs. The first uncached build includes offline Restore and a private compilation to resolve compiler references. Changing a consumer app does not change the inputs to runtime synchronization.

Maintainers review the shared and version-specific mappings alongside the runtime source pin. Refresh package locks and the product selection from a qualified workspace with `bazelisk run //tests/suites:dotnet -- run --file scripts/lock-runtime.cs -- "$workspace" msbuild/source_runtime/<ver>/linux-arm64`.

#### Standalone ASP.NET Core

```starlark
dotnet.runtime(source = True, name = "dotnet", version = "11.0.1", kind = "aspnetcore-standalone")
use_repo(dotnet, "dotnet")
register_toolchains("@dotnet//:pack_sdk_registered", "@dotnet//:runtime_registered")
```

Adds source-built `Microsoft.AspNetCore.App` and `:aspnet_targeting_pack` on top of standalone CoreCLR 11 ([example](../examples/standalone-aspnet-11/README.md); reserves `_web`; `:package_test` unavailable). `msbuild_runtime_layout(base_layout = ...)` composes ASP.NET Core onto a typed CoreCLR layout. `MSBuildProductInfo` (`product` on toolchains and `MSBuildRuntimeInfo`) enforces matching `runtime_identifier`, `runtime_version`, `sdk_version`, `frameworks`, and provenance. Refresh the ASP.NET inventory with `bazelisk run //tests/suites:dotnet -- run --file scripts/aspnet/lock-aspnet.cs -- /path/to/extracted`.

### Run with a source-built .NET 11 runtime

`dotnet.runtime(source = True, name = "app_runtime", version = "11.0.1", platforms = ["linux-arm64"])` defaults to `kind = "aspnetcore"` (full VMR build; see [examples/source-runtime-11](../examples/source-runtime-11/README.md)).

### Custom SDK toolchains and action inputs

`msbuild_sdk` wraps a downloaded or Bazel-produced layout beside its declared `dotnet`/`dotnet.exe` (register `<name>_registered` and `<name>_runtime_registered`; host-path SDK repos are unsupported). Adapters require C# 12, .NET 10+, and MSBuild 18+ (SDK 8/9 unsupported). Optional flags: `share_native_runtime = True` (register `<name>_native_runtime_registered` first for configuration-independent layouts) and `reuse_sdk_assemblies = True` (loads MSBuild from the SDK in Sync/GraphBuild; qualified on macOS ARM64). Execution toolchains expose `components.{host,runtime,compiler,targets,nuget,packs,optional,other}`, `tc.runtime`, `tc.managed`, `tc.restore`, and `tc.sdk`.

When the worker and target differ, include both platforms in `dotnet.sdk(platforms = [...])` and register `@dotnet//:all`. For example, use `["linux-arm64", "osx-arm64"]` for a Linux ARM64 worker and a Mac ARM64 target. The worker SDK builds the managed tools. The target SDK supplies `dotnet` and the SDK files for runnable Sync and the default VSTest runner. The managed test adapter and Explain run with a target runtime. Both SDKs must have the same version. An application `runtime_host` does not provide a complete SDK. For a managed launcher built on a different OS or CPU, the rules set `DOTNET_ReadyToRun=0` so the target runtime compiles the portable IL in the worker SDK dependencies. See [cross-OS execution](support.md#macos-client-with-debian-arm64-workers) and [launcher limits](support.md#native-aot-tools).

## Runtimes

Override the execution host independently of compilation with `dotnet.runtime`:

```starlark
dotnet.runtime(name = "app_runtime", version = "10.0.12")  # kind = "coreclr" (default) or "aspnetcore"
use_repo(dotnet, "app_runtime")
```

Pass `runtime_host = "@app_runtime//:runtime"` to `msbuild_graph_binary`/`msbuild_graph_test` (same `MODULE.bazel.lock`, `platforms`, `metadata_urls`, and `--lockfile_mode=error` flow as `dotnet.sdk`; app `runtimeconfig` governs roll-forward). Source-built `msbuild_runtime` targets use the same `runtime_host` attribute ([JIT handoff](support.md#unchanged-jit-tests)).

## Native AOT tools

Bazel lazily selects [native-v0.1.1](https://github.com/keegan-caruso/msbuild-bazel/releases/tag/native-v0.1.1) separately for worker actions and target launchers (`osx-arm64`, `linux-arm64`, `linux-x64`, `win-x64`) with SHA-256 verification ([msbuild/native_tools.bzl](../msbuild/native_tools.bzl)). Disable release bindings (e.g., on musl or older glibc) via `build --@rules_msbuild//msbuild:native_helpers=false`.

The declared SDK bootstraps managed tools directly with `dotnet exec` and a private offline MSBuild project, including when native helpers are enabled. Copying a runtime tree uses the execution platform’s native launcher or a registered execution SDK. Register an SDK for that platform when disabling native helpers, even if you already have a target runtime.

Publish and package locally with `bazelisk build //tests/suites:native_tools` (or copy and optionally upload an archive with `bash scripts/release-native-tools.sh .cache/host-release [$TAG]`), and register custom binaries with `msbuild_native_tools` or `native_tools_archive`:

```starlark
native_tools_archive = use_repo_rule("@rules_msbuild//msbuild:extensions.bzl", "native_tools_archive")
native_tools_archive(
    name = "host_tools",
    runtime_identifier = "linux-x64",
    urls = ["https://artifacts.example.org/v1/rules-msbuild-tools-linux-x64.tar.gz"],
    sha256 = "REPLACE_WITH_ARCHIVE_SHA256",
)
register_toolchains("@host_tools//:tools", "@host_tools//:tools_target")
```

Register `<name>` for actions and `<name>_target` for launchers. Register both when replacing the defaults on one platform. The release has no native helpers for `osx-x64` and `win-arm64`. Windows shell launchers require a launcher template, a launcher maker and a Windows Bash executable. Set `BAZEL_SH` to the full path to `bash.exe` on Windows. A POSIX worker's `/bin/bash` cannot serve as the Windows interpreter. See [qualification](support.md#native-aot-tools).

## Tests

- **Protocols (`test_protocol`):** `executable` (default; `expected_exit_code` 0–255), `mtp` (direct execution; requires TRX reporter), or `vstest` (SDK runner by default, or a locked `test_runner` with optional `test_adapters`). Init auto-detects `Microsoft.NET.Test.Sdk` + xUnit/NUnit/MSTest adapters and MTP (`UseMicrosoftTestingPlatformRunner`, `EnableMSTestRunner`, `xunit.v3.mtp-v2`).
- **Options:** `data_paths`, `env`, `test_working_directory`, `test_output_dirs`, `test_settings`/`test_settings_output`, `--test_filter` (`test_filter_argument` for MTP), and `allow_empty_tests` (MTP and VSTest). Use distinct relative output directories with no nesting. See [test_options.bzl](../msbuild/private/test_options.bzl).
- **Read-only runfiles** are automatic for split POSIX binaries and executable tests when Sync identifies a fixed set of outputs, `UseAppHost=false` and the dotnet host has no custom environment. Set `native_runfiles = False` for writable files or dynamic copies, or `True` to require read-only execution. A custom test working directory, output directories or a nonzero expected exit code selects writable staging by default. Each `data_paths` destination must be a distinct relative file and avoid collisions with runtime files, including case-only differences.
- **MTP and VSTest** consume eligible split outputs directly through a launch manifest, skipping the intermediate runtime tree. Each invocation still needs private writable files for test outputs, VSTest adapter discovery beside the assembly and coverage instrumentation. Keep `native_runfiles` unset for these protocols.
- **Sharding (`shard_count`):** Supported for MTP (≥2.3, JSON discovery + UID filters) and VSTest (case-insensitive FQN partitioning; runtime-only filter fallback runs shard 0). Executable tests remain unsharded.
- **Coverlet coverage (`bazel coverage //:tests --combined_report=lcov`):** Set `test_coverage = "coverlet"` (qualified: `coverlet.MTP` **10.1.1**, `coverlet.collector` **6.0.4**). VSTest targets pass a `{package: path}` dict in `test_coverage_collector` (and similarly in `test_runner` and `test_adapters`). Only coverage builds include the collector in test runfiles and generate the source map. Emits LCOV to `bazel-out/_coverage/_coverage_report.dat` for declared C# `srcs`/`input_paths` (use graph labels with `--instrumentation_filter`). F# and directory sources are unqualified.

```starlark
msbuild_graph_test(
    name = "tests", graph = ":graph", project = "Tests/Tests.csproj",
    test_protocol = "vstest",
    test_runner = {"//packages:microsoft.testplatform.cli": "contentFiles/any/net10.0/vstest.console.dll"},
    test_adapters = {"//packages:xunit.runner.visualstudio": "build/net8.0"},
    test_coverage = "coverlet",
    test_coverage_collector = {"//packages:coverlet.collector": "build/netstandard2.0"},
)
```

## Restricted execution platforms

If an executor blocks local MSBuild worker pipes, declare `@rules_msbuild//msbuild:restricted_ipc` on the execution platform (selects `-m:1` per Restore/qualification/Build while preserving Bazel action parallelism), or pass `--@rules_msbuild//msbuild:single_node=true`:

```starlark
platform(name = "restricted", parents = ["@platforms//host"], constraint_values = ["@rules_msbuild//msbuild:restricted_ipc"])
```

## Graph caching

Bazel owns all action caching (sync preparation, Restore, Build, Pack/Publish, and tests); a miss runs a fresh MSBuild graph. Configure a trusted AC/CAS endpoint with `--remote_cache=http://cache:9090 --remote_download_outputs=all` (add `--remote_upload_local_results=false` for read-only consumers). Windows builds and Sync run with the caller's permissions. Pass `qualification` on Sync targets and all `app_graph` parameters after `debug_binlog` by name.

## Local Debug source paths and watch

`app_graph(name = "graph", debug_source_root = "/absolute/checkout")` writes an explicit local directory into Debug PDBs (requires `configuration = "Debug"` on all nodes and ordinary fresh Build; no `,`, `=`, `;`, or newlines; incompatible with prepared Restore or coverage). For a reproducible macOS ARM64 `dotnet watch` hot-reload / restart-on-edit handoff, run `bash scripts/managed.sh tests/graph_build/Applications/Applications.csproj watch /tmp/fresh-graph-watch` then `watch.sh` (or `watch-restart.sh`). See [qualification](support.md#local-debug-watch-and-hot-reload).

## Migrations

### Migrating archive declarations

`dotnet.sdk_archive` and `dotnet.runtime_archive` were removed (private/custom archive URLs have no direct replacement; wrap custom layouts with `msbuild_sdk`):

| Previous | Replacement |
| --- | --- |
| Official SDK archive | `dotnet.sdk(name = "dotnet", version = "11.0.101")` + `register_toolchains("@dotnet//:all")` |
| Official runtime archive | `dotnet.runtime(name = "app_runtime", version = "11.0.1")` + `runtime_host = "@app_runtime//:runtime"` |
| Source SDK archive | [`dotnet.sdk(source = True, ...)`](../examples/source-sdk-app/MODULE.bazel) |
| Source runtime archive | [`dotnet.runtime(source = True, ...)`](../examples/standalone-runtime-11/MODULE.bazel) |

Replace `platform` with `platforms = [...]` and regenerate `MODULE.bazel.lock`.
