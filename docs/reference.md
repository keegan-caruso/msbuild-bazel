# API reference

Load BUILD rules and providers from `@rules_msbuild//msbuild:defs.bzl`; load Bzlmod extensions from `@rules_msbuild//msbuild:extensions.bzl`.

## Bzlmod extensions (`extensions.bzl`)

### `dotnet.sdk`

Automatically registers compiler and runtime toolchains (root module declarations first, in order; explicit root registrations win). Give each SDK a unique `name`.

| Attribute | Default | Description |
| --- | --- | --- |
| `name` | `"dotnet"` | SDK repository name |
| `version` / `global_json` | — | Specify one: exact version or `//:global.json` label (supports `disable`, `patch`, `latestPatch`, `latestFeature`, `allowPrerelease`) |
| `platforms` | `["auto"]` | `linux-{arm64,x64}`, `osx-{arm64,x64}`, `win-{x64,arm64}` |
| `metadata_urls` | `[]` | Optional `releases.json` mirrors for downloaded SDKs with bundled runtimes |
| `releases_json` | — | Checked-in release manifest label (URLs + SHA-512; downloaded + bundled runtime; omit `metadata_urls`) |
| `register` | `True` | `False` skips automatic toolchain registration (`--extra_toolchains` and explicit registration still work) |

Use `use_repo(dotnet, "<name>")` for `@<name>//:doctor` and (with remote `global_json` roll-forward) `@<name>//:update`.

### `dotnet.runtime`

Declares an execution host independent of the compiler SDK (`runtime_host = "@<name>//:runtime"`).

| Attribute | Default | Description |
| --- | --- | --- |
| `name`, `version` | *(required)* | Repository name and runtime version |
| `kind` | `""` | `"coreclr"` or `"aspnetcore"` |
| `platforms` | `["auto"]` | Same platform choices as `dotnet.sdk` |
| `metadata_urls` | `[]` | Optional mirrors for downloaded runtimes |

### `dotnet_source.sdk` and `dotnet_source.runtime`

Load `dotnet_source` from `@rules_msbuild//msbuild/source_sdk:extensions.bzl`. Choose one Linux platform per declaration, `linux-arm64` (default) or `linux-x64`. See [source examples and toolchain registration](advanced.md#source-built-sdks-and-standalone-runtimes).

- `sdk` builds 11.0.101 from signed VMR source. Set `components = True` to separate stages and optionally `split_fsharp = True` to cache F# separately. Use `runtime = "standalone"` for standalone CoreCLR 11.0.1 packs. Add `source = False` to use a downloaded compiler with these packs. Register `@dotnet_source_toolchains//:all` for automatic selection. Set `register = False` to omit a candidate from that hub.
- `runtime` takes a repository `name` and a pinned `version`. Use `kind = "coreclr"` for standalone 10.0.16 or 11.0.1, or `kind = "aspnetcore-standalone"` for standalone ASP.NET Core 11.0.1. With no kind, 11.0.1 selects VMR and 10.0.16 selects standalone CoreCLR.

### `nuget.lock`

```starlark
nuget = use_extension("@rules_msbuild//msbuild:extensions.bzl", "nuget")
nuget.lock(name = "nuget", lockfile = "//:nuget.lock.json", extract = {"my_assets": "Pkg/1.0.0"})
use_repo(nuget, "nuget", "my_assets")
```

`@nuget//:packages` provides `MSBuildPackageLockInfo`; `@nuget//:archives` exposes `.nupkg` files.

## Workspace shortcut (`msbuild_workspace`)

Map target names to distinct project paths in the root `BUILD.bazel`, keying `test_options` by project path. Avoid reserved names: `graph_sources`, `graph_partition_restore`, `publish_graph_sources`, and the `graph__` prefix.

```starlark
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_workspace")
load(":graph.generated.bzl", "app_graph")

exports_files(["global.json"])

msbuild_workspace(
    name = "workspace",
    graph = app_graph,
    apps = {"app": "App/App.csproj"},
    libraries = {"lib": "Library/Library.csproj"},
    tests = {"unit": "Tests/Tests.csproj"},
    test_options = {"Tests/Tests.csproj": {"test_working_directory": "work"}},
)
```

For the first `bazel run //:sync`, omit the `graph.generated.bzl` load and `graph`. Adds `//:workspace` (alias for `//:graph`), `//:tests` (all tests), `<app>_publish`, `update`, `upgrade`, and `explain`. Optional: `package_lock = "@nuget//:packages"` (adds `update_packages`), `mappings = "mappings.json"`, and `entry = "dirs.proj"` / `"Example.slnx"` (Traversal preserves `TraversalGlobalProperties` and `AdditionalProperties`, uses `ProjectReference` conditions and `IsPackable`/`IsPublishable`, and does not support per-reference execution switches).

## Contracts, Sync, and Project Groups

| Rule | Purpose |
| --- | --- |
| `msbuild_contract` | Build-time JSON contract (`projects` + `srcs`, `group`, or `groups`). Common attrs: `configuration` (`"Release"`), `framework`, `package_lock`, `package_locks`, `package_inputs`, `mappings`, `inputs`, `build_inputs`, `bindings`, `qualification_mode`, `full_sync`. |
| `msbuild_sync` | Runnable publisher (`bazel run //:sync`) writing `graph.generated.json` and `graph.generated.bzl`. |
| `msbuild_project_group` | Declares C#/F#/VB `projects`, `framework`/`frameworks`/`project_frameworks`, `srcs`, `shared_srcs`, direct `deps`, `assembly_names`, `output_paths` (workspace-relative final dir matching `TargetPath`), `executable_projects`, `winexe_projects`. |
| `msbuild_nuget_update` | Online NuGet lock updater (`bazel run //:update_packages`) writing `packages.lock.json` and `nuget.lock.json`. Uses a temporary HTTP cache by default (`--no-http-cache`). To reuse responses, run `bazel run //:update_packages -- --http-cache /path/to/cache`. |
| `msbuild_init` / `msbuild_update` / `msbuild_explain` | Workspace initialization, disposable refresh, and incremental input diffing. |

For multi-root contracts (`groups = [":app", ":tests"]`), use `--output_groups=group_contract_<name>` or `+group_contracts` and set `group` on each `msbuild_graph`. Declare files probed by `Exists(...)` or `GetPathOfFileAbove(...)` in `srcs`/`shared_srcs` (use a dedicated marker file; missing/wildcard probes are unsupported).

### One target per managed project

`msbuild_library`, `msbuild_binary`, and `msbuild_test` each add their `.csproj`/`.fsproj`/`.vbproj` to `srcs`, create `<name>_group` and `<name>_graph`, and derive Sync/Build edges from `deps`.

```starlark
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_binary", "msbuild_contract", "msbuild_library", "msbuild_test")

msbuild_library(name = "lib", project = "Library/Library.csproj", framework = "net11.0", srcs = glob(["Library/*.cs"]))
msbuild_binary(name = "app", project = "App/App.csproj", framework = "net11.0", srcs = glob(["App/*.cs"]), deps = [":lib"])
msbuild_test(name = "tests", project = "Tests/Tests.csproj", framework = "net11.0", srcs = glob(["Tests/*.cs"]), deps = [":lib"])

msbuild_contract(name = "contract", groups = [":app_group", ":tests_group"])
```

Optional attrs: `shared_srcs`, `assembly_name`, `output_path`, `output_type` (`"Exe"` default for binaries/executable tests, `"WinExe"`, or `"Library"` default for `vstest`), plus `msbuild_graph_test` options on `msbuild_test`. F#/VB groups use the full SDK (F# requires implicit `FSharp.Core` in `package_lock`); F# groups and locked VB/multi-TFM groups build dependencies together.

- **Multiple target frameworks:** Pass `frameworks = ["net11.0", "net10.0"]` (select a non-default output with `framework = "net10.0"`). Inner builds must share assembly name, output type, and default output dirs; split dependencies must provide matching frameworks.

#### Separate Bazel packages

Project macros default to `contract = ":contract"` at the workspace root. In subpackages, specify `contract` explicitly and use package-relative `project` and `srcs`, target-label `deps` (e.g. `//Library:library`), and exported `shared_srcs` (e.g. `//:global.json`). Visibility propagates to `<name>_group` and `<name>_graph`. The `testonly` attribute applies to the exposed target only. Lower-level `msbuild_project_group`/`msbuild_contract` still take workspace-relative paths.

A library in `Library/BUILD.bazel` can declare its own contract.

```starlark
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_contract", "msbuild_library")

msbuild_contract(name = "lib_contract", group = ":lib_group")
msbuild_library(name = "lib", contract = ":lib_contract", project = "Library.csproj", framework = "net11.0", srcs = glob(["*.cs"]))
```

### Automatic qualification

Both `msbuild_sync` and `msbuild_contract` accept `qualification_mode`. Declare a default inventory with `package_lock` and any additional inventories in `package_locks`. Each label must occur once. Supplemental locks never select the default.

| Mode | Behavior |
| --- | --- |
| `"auto"` (default) | Live Sync without locks uses `none`. Plain package-free C# contracts use `membership`. Other snapshots and locked graphs use `full`. |
| `"full"` | Read source contents and run offline Restore and compiler input qualification. Equivalent to `full_sync = True` on a contract. |
| `"restore"` | Run offline Restore without compiler input qualification. |
| `"none"` | Evaluate without offline Restore or compiler input qualification. |
| `"membership"` | Track Compile paths on package-free C# contracts only. |
| `"inferred"` | Infer references for declared, locked POSIX snapshots with reviewed SDK projects and a reference boundary. Requires isolated projects or supported single-framework direct references. Unsupported scopes fail. |

Package-free C# contracts (`Microsoft.NET.Sdk` / `.Web`) containing only `.csproj`, `.cs`, and optional `global.json` (literal properties and simple `Compile`/`ProjectReference` items, no conditions/expressions/imports/tasks) track `.cs` paths without reading source contents during Sync. Including imports (e.g. `Directory.Build.props`) or setting `full_sync = True` runs full source qualification and offline Restore. NativeAOT also requires `managed_sdk = False` on `msbuild_graph`.

## Graph builds, launchers, tests, and outputs

### `msbuild_graph`

| Option | Default behavior |
| --- | --- |
| `managed_sdk` | Managed SDK components for C# contracts; full SDK for raw JSON and NativeAOT |
| `cache_restore` | Separate cached Restore for eligible locked graphs, groups, and partitions on POSIX |
| `split_outputs` | Individual outputs on eligible plain C# groups and generated builds; locked groups require a reviewed reference boundary + explicit `True` |

Set `False` to disable; explicit `True` requires compatible inputs. Build-time contracts supply their own `srcs` and default `package_lock`. Pass `srcs` to `msbuild_graph` only with raw JSON contracts. Use `external_projects = [":lib_build"]` (and optional `output_layouts`) on split grouped builds; use a whole graph (raw JSON or ordinary `msbuild_contract`) for `bindings` and `input_paths`.

```starlark
msbuild_graph(
    name = "custom_build",
    contract = "graph.generated.json",
    srcs = SOURCES,
    target = "Build",                   # "Build" | "Pack" | "Publish" | "DesignTimeBuild"
    bindings = [":my_tool"],
    input_paths = {":gen": "App/Generated.cs"},
    env = {"MY_VAR": "1"},              # supports select()
    args = ["-p:MyProp=1"],             # supports select()
)
```

For synchronized Traversal graphs, `app_graph(target = "Pack"|"Build"|"Publish", partitions = "auto", split_outputs = True)` splits eligible C# projects automatically (falling back to a whole graph when references vary global properties).

Output groups: `+diagnostics` (`report.json`, plus `report.binlog` with `debug_binlog = True`), `+intermediates` (`retain_intermediates = True`), `+workspace` (on split graphs), `+runner`.

### `msbuild_graph_binary` and `msbuild_graph_test`

Select `project` (plus `framework` if multi-targeted) from a `Build` or `Publish` graph, or pass a workspace-relative `assembly` path when metadata is absent.

```starlark
msbuild_graph_binary(name = "app", graph = ":graph", project = "App/App.csproj")

msbuild_graph_test(
    name = "tests",
    graph = ":graph",
    project = "Tests/Tests.csproj",
    test_protocol = "vstest",     # "executable" (default) | "mtp" | "vstest"
    test_runner = {"@nuget//:microsoft.testplatform.cli__18.13.0": "contentFiles/any/net10.0/vstest.console.dll"},
    test_adapters = {"@nuget//:xunit.runner.visualstudio__4.0.2": "build/net8.0"},
    test_coverage = "coverlet",
    test_coverage_collector = {"@nuget//:coverlet.collector__10.1.1": "build/netstandard2.0"},
    shard_count = 3,
)
```

- **NuGet labels:** `@nuget//:<lowercase_id>__<version>` from `nuget.lock.json`.
- **VSTest** requires one locked `test_runner`. For Init or Gazelle, add `<PackageReference Include="Microsoft.TestPlatform.CLI" Version="18.13.0" PrivateAssets="all" ExcludeAssets="all" />` to each VSTest project. Handwritten rules can map other package layouts explicitly.
- **Runtime hosts** default to the target runtime toolchain. Set `runtime_host` to select a custom host. MTP with `corerun` also requires a dotnet `adapter_host`. VSTest requires a dotnet runtime. Windows PE launchers need a matching target SDK with an apphost template, supplied by the runtime toolchain or a full SDK `adapter_host`.
- **Options:** `expected_exit_code` (0–255, `executable` only), `test_settings` / `test_settings_output`, `test_working_directory`, `test_output_dirs`, `test_filter_argument` (MTP), `allow_empty_tests`, `data_paths`, `env`, `runtime_host`, `native_runfiles`.
- **Sharding** fails when discovery finds zero tests, including filtered runs. Empty individual shards are valid. With `allow_empty_tests = True`, shard 0 can run an unresolved VSTest filter for data rows exposed only at execution.
- **Coverage:** `bazel coverage //:tests --combined_report=lcov` (`bazel-out/_coverage/_coverage_report.dat`).

### Layouts, outputs, packages, and tools

| Rule | Purpose |
| --- | --- |
| `msbuild_graph_layout` | Export one project's runtime dir (`project`, optional `framework`) or merge multiple (`projects = {"P|tfm": "."}`). |
| `msbuild_graph_output` | Export one file/dir by `path`, or `project` + `artifact = "implementation"\|"reference"\|"symbols"`, or `intermediate = True`. |
| `msbuild_restore_output` | Export a prepared Restore file or directory by `graph`, `path` and optional `directory = True`. |
| `msbuild_nuget_package` | Validate/extract a source `.nupkg` (`archive_sha256`, `content_hash`) or Pack `.nupkg`. |
| `msbuild_package_lock` | Assemble a closed `MSBuildPackageLockInfo` from `msbuild_nuget_package` targets, including transitive `deps`. Generated NuGet inventories require flat packages without `deps`. |
| `msbuild_tool` | Bind `layout` + `entry_point` to an MSBuild `property_name` (`MSBuildBindingInfo`). |
| `msbuild_layout`, `msbuild_runtime`, `msbuild_runtime_layout`, `msbuild_sdk` | Compose custom layouts, execution hosts (`runtime_host`), and SDK toolchains. |

`msbuild_runtime` stages its layout by default. Set `in_place_runfiles = True` to launch `dotnet` or `dotnet.exe` directly when every layout member is an individual file already at its destination beside the host. Tree inputs, renames, and duplicate destinations fail analysis in this mode. To supply a separate host file set, use `runfiles_entry` and `runfiles_files` together and omit `in_place_runfiles`.

`msbuild_sdk(files = [...])` accepts files, filegroups, and tree artifacts rooted beside `dotnet`. For SDK producers that already provide `MSBuildSdkLayoutInfo` on every label, set `declared_layout = True` to reuse the declared subsets.

### Providers

See [Starlark provider compatibility](providers.md).

## SDK extension authors

Load [`@rules_msbuild//msbuild:extension_api.bzl`](../msbuild/extension_api.bzl) from custom repository and rule implementations. The files in `//msbuild/private` restrict Starlark loads. Existing BUILD rules still use `defs.bzl`.

```starlark
load("@rules_msbuild//msbuild:extension_api.bzl", "SDK_PLATFORMS", "sdk_constraint_names")

linux_arm64 = SDK_PLATFORMS["linux-arm64"]
generated_constraints = json.encode(sdk_constraint_names("linux-arm64"))
```

| Task | API |
| --- | --- |
| Declare SDK repositories | `SDK_PLATFORMS[rid]` gives constraint labels. `sdk_constraint_names(rid)` returns canonical strings for generated BUILD files. Use `reserve_repository(names, name)` to reject duplicate names, `global_json_sdk(text)` to read SDK settings and `sdk_archive` with `urls`, `integrity`, `version`, `runtime_version` and `platform` for a verified download. |
| Generate SDK host checks | `sdk_doctor_script(ctx, version, runtime, platforms, selection)` supplies Bash functions and settings. `quote` escapes one shell argument and `SH_BINARY_LOAD` loads the shell rule in generated BUILD files. |
| Register an SDK hub | `sdk_toolchain_hub(name, sdks, direct)` takes a map from SDK name to platform identifiers. List repositories providing native runtime toolchains in `direct`. Other entries use per-platform repositories. |
| Describe an SDK layout | `sdk_layout_info(dotnet, files)` classifies files beside the muxer. `sdk_file_layout` performs this for a filegroup. `sdk_declared_layout` takes explicit subsets and `sdk_apphost` declares the matching template. `MSBuildSdkLayoutInfo` carries `dotnet`, the `pack_compiler`, `aspnet_ref`, `runtime` and `host_runtime` depsets, and a `runtime_roots` map for individually declared roots. |
| Register runtimes | `sdk_runtime` binds a layout to its muxer. Register `sdk_runtime_toolchain` for a target platform or `sdk_native_runtime_toolchain` for a matching execution and target platform under `RUNTIME_TOOLCHAIN`. |
| Run a managed helper | `bootstrap_project` builds a declared tool project with the selected SDK. `managed_action` uses a host with `dotnet` and `runner` files plus `runtime` and `runner_support` depsets. Use `DOTNET_ISOLATED_ENV` for SDK defaults, `graph_resources` for local scheduling and `SHELL_TOOLCHAIN` for shell actions. |
| Read a package lock | `locked_package_archives(lock)` accepts the same [`MSBuildPackageLockInfo`](providers.md#packages) as `defs.bzl`. For a nonempty canonical NuGet inventory, read `packages` as (ID, version, archive file) tuples and pass `inputs` to `depset(transitive = ...)` to include validations. Otherwise it returns `None`. |
| Check graph outputs | `safe_relative_path(path)` checks workspace-relative syntax. `require_output_layout(graph, path, directory = True)` rejects omitted project layouts under a requested directory. Use an empty path to check the whole workspace. |

## Inspect a workspace (`msbuild_inspect`)

Evaluates projects offline in a temporary workspace (no Restore/target execution) and writes a JSON report (`directories`, `projectReferences`, `ownedSources`, `sharedSources`, `diagnostics`, `requiresFullSync`, `requiresWholeGraph`):

```sh
bazel run @rules_msbuild//tools/ProjectSync:inspect -- --output inspection.json --exclude vendor
```

For Traversal offline, pass `--sdk-archive /abs/path/microsoft.build.traversal.4.1.82.nupkg` or use `msbuild_inspect(sdk_packages = [...])`.

## Build flags

| Flag | Default | Purpose |
| --- | --- | --- |
| `--@rules_msbuild//msbuild:sandbox_inputs` | `false` | Direct local Bazel symlink-sandbox reads for eligible partitioned builds (and disjoint package-free C# groups with explicit `cache_restore = True`). |
| `--@rules_msbuild//msbuild:single_node` | `false` | Restrict MSBuild to `-m:1` (auto-enabled by `@rules_msbuild//msbuild:restricted_ipc`). |
| `--@rules_msbuild//msbuild:env` | `[]` | Repeatable `K=V` env vars for Build/Restore (rejects reserved keys like `DOTNET_ROOT`, `TZ`, `LANG`, `Deterministic`). |
| `--@rules_msbuild//msbuild:args` | `[]` | Repeatable MSBuild property args (e.g. `-p:Foo=Bar`) for Build/Restore. |
