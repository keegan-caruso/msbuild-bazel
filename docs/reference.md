# API reference

Load all BUILD rules and providers from `@rules_msbuild//msbuild:defs.bzl`, and all Bzlmod extensions from `@rules_msbuild//msbuild:extensions.bzl`.

## Bzlmod extensions (`extensions.bzl`)

### `dotnet.sdk`

The `dotnet_toolchains` repository automatically registers compiler and runtime toolchains. Bazel tries the root module’s SDKs in declaration order before those of dependencies. Give each SDK a unique repository name. Explicit root registrations still take priority.

| Attribute | Default | Description |
| --- | --- | --- |
| `name` | `"dotnet"` | SDK repository name |
| `version` / `global_json` | — | Specify exactly one: exact SDK version or `//:global.json` label (supports `disable`, `patch`, `latestPatch`, `latestFeature`, `allowPrerelease`) |
| `platforms` | `["auto"]` | Downloaded: `linux-arm64`, `linux-x64`, `osx-arm64`, `osx-x64` (add `win-x64`/`win-arm64` for Windows). Source or standalone: one of `["linux-x64"]` or `["linux-arm64"]` (default) |
| `source` | `False` | Build SDK 11.0.101 from signed VMR source on a [matching Debian 13 worker](advanced.md#source-built-sdks-and-standalone-runtimes) |
| `components`, `split_fsharp` | `False` | With `source = True`, `components` separates runtime, compiler, ASP.NET Core, and SDK assembly. Set `split_fsharp` to cache F# separately from the compiler |
| `runtime` | `"bundled"` | `"bundled"` or `"standalone"` (pairs compiler with source-built CoreCLR 11.0.1 packs) |
| `metadata_urls` | `[]` | Optional `releases.json` mirrors for downloaded SDKs |
| `releases_json` | — | Label of a checked-in .NET release manifest containing archive URLs and SHA-512 hashes. Use with a downloaded SDK and bundled runtime. Omit `metadata_urls` and [update the manifest](advanced.md#testing-and-distributing-an-sdk-candidate) to change the pin. |
| `register` | `True` | Set to `False` to keep this SDK and its runtime out of the automatic toolchain registrations. Explicit registrations and `--extra_toolchains` still work. |

Add `use_repo(dotnet, "<name>")` for direct access to `@<name>//:doctor` (environment & `--storage` check) and, for root `global_json` roll-forward pins using remote metadata, `@<name>//:update`.

### `dotnet.runtime`

Registers an execution runtime host independently of the compiler SDK (pass as `runtime_host = "@<name>//:runtime"` to binaries and tests).

| Attribute | Default | Description |
| --- | --- | --- |
| `name`, `version` | *(required)* | Repository name and runtime version |
| `kind` | `""` | `"coreclr"`, `"aspnetcore"`, or (with `source = True`) `"aspnetcore-standalone"` |
| `source` | `False` | Build runtime from source on a [matching Debian 13 worker](advanced.md#source-built-sdks-and-standalone-runtimes) (`10.0.16` or `11.0.1`) |
| `platforms` | `["auto"]` | For source builds choose `["linux-x64"]` or `["linux-arm64"]` (default) |
| `metadata_urls` | `[]` | Optional mirrors for downloaded runtimes |

### `nuget.lock` and `native_tools_archive`

```starlark
nuget = use_extension("@rules_msbuild//msbuild:extensions.bzl", "nuget")
nuget.lock(name = "nuget", lockfile = "//:nuget.lock.json", extract = {"my_assets": "Pkg/1.0.0"})
use_repo(nuget, "nuget", "my_assets")
```

- `@nuget//:packages` provides `MSBuildPackageLockInfo` for `msbuild_contract` / `msbuild_sync` / `msbuild_graph`; `@nuget//:archives` exposes `.nupkg` files.
- `native_tools_archive(name, runtime_identifier, urls, sha256)` registers custom Native AOT helper binaries (`@<name>//:tools` and `@<name>//:tools_target`).

## Workspace shortcut (`msbuild_workspace`)

In the root `BUILD.bazel`, map target names to distinct project paths, even for a single project. Key `test_options` by project path. Keep target names distinct from generated labels, including `graph_sources`, `graph_partition_restore`, `publish_graph_sources` (with apps) and the `graph__` prefix reserved for partitions.

This example uses the [quickstart projects](../examples/quickstart/README.md).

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

For the first `bazel run //:sync`, omit both the generated file load and `graph`. Add them back to build `//:workspace` (an alias for `//:graph`), run `//:app`, build the `//:lib` and `//:app_publish` layouts, or test `//:unit`. Each app gets its own `<name>_publish` target. Use `//:tests` to run all tests.

The macro also declares `update`, `upgrade` and `explain`. Add `package_lock = "@nuget//:packages"` for locked packages and the `update_packages` target. Use `mappings = "mappings.json"` for custom inputs.

Use `entry = "dirs.proj"` for [Traversal](getting-started.md#initialize-a-traversal-workspace) or `entry = "Example.slnx"` for a solution. Init sets this automatically with `--traversal` or `--solution`. Sync and NuGet update start from that single entry. The dictionaries expose targets for projects in the evaluated graph. Without `entry`, each listed project is a graph root.

Traversal preserves `TraversalGlobalProperties` and per-reference `AdditionalProperties`. Use a condition on `ProjectReference` to select projects at evaluation time. Set `IsPackable` or `IsPublishable` to `false` in a leaf project to exclude it from Pack or Publish. Traversal's execution-time switches on individual references (`Build`, `Pack`, `Publish`, `Targets`) are unsupported by static graph builds.

When migrating to dictionaries, give the aggregate build a separate name, move `project` into `apps` or `libraries`, drop `library`, and name each test. Replace `//:publish` with the app’s publish target. To maintain an older generated `BUILD.bazel` manually, remove its `# ProjectSync selection` comment before editing.

## Contracts, Sync, and Project Groups

| Rule | Purpose |
| --- | --- |
| `msbuild_contract` | Build-time JSON contract (`projects` + `srcs`, `group`, or `groups`). Non-executable. |
| `msbuild_sync` | Runnable workspace publisher (`bazel run //:sync`) emitting `graph.generated.json` and `graph.generated.bzl`. |
| `msbuild_project_group` | Declares C#, F# and Visual Basic `projects`, target frameworks, `srcs`, `shared_srcs`, direct `deps`, optional `assembly_names`, `output_paths`, `executable_projects`, and `winexe_projects`. |
| `msbuild_nuget_update` | Runnable online NuGet lock updater (`bazel run //:update_packages`), writing native `packages.lock.json` and `nuget.lock.json`. |
| `msbuild_init` / `msbuild_update` / `msbuild_explain` | Workspace initialization, disposable refresh, and incremental input diffing. |

For custom `OutputPath` or `BaseOutputPath`, set `output_paths = {"App/App.csproj": "artifacts/App/Release/net11.0"}` on the group. Use the final workspace-relative directory containing the assembly. Sync checks it against MSBuild’s evaluated `TargetPath`. Each split project needs a distinct directory.

Declare files tested by `Exists(...)` or found by `$([MSBuild]::GetPathOfFileAbove(...))` in the probing group’s `srcs` or `shared_srcs`. Use a separate marker file for probes because split builds omit dependency `.cs` files. Missing files, wildcard paths, and other filesystem functions are unsupported. Use `full_sync = True` for conditions or expressions in otherwise plain C# snapshots.

### One target per managed project

You can declare the projects and one shared contract in the root `BUILD.bazel`. Each macro adds its `.csproj`, `.fsproj` or `.vbproj` to `srcs` and derives both Sync and Build edges from `deps`.

```starlark
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_binary", "msbuild_contract", "msbuild_library", "msbuild_test")

msbuild_library(
    name = "lib",
    project = "Library/Library.csproj",
    framework = "net11.0",
    srcs = glob(["Library/*.cs"]),
)

msbuild_binary(
    name = "app",
    project = "App/App.csproj",
    framework = "net11.0",
    srcs = glob(["App/*.cs"]),
    deps = [":lib"],
)

msbuild_test(
    name = "tests",
    project = "Tests/Tests.csproj",
    framework = "net11.0",
    srcs = glob(["Tests/*.cs"]),
    deps = [":lib"],
)

msbuild_contract(name = "contract", groups = [":app_group", ":tests_group"])
```

Build `//:lib` for the library layout, run `//:app`, or test `//:tests`. If Tests references App instead of Library, change its `deps` to `[":app"]`. Each macro creates `<name>_group` for the contract and `<name>_graph` for the build. List the root groups in the contract. To use a different contract name, set `contract` on every project in that graph.

Use `shared_srcs` for shared inputs, `assembly_name` for a custom assembly basename and `output_path` for its final directory. Binaries and executable tests default to `output_type = "Exe"` and also accept `"WinExe"`. Pass test options directly to `msbuild_test`. With `test_protocol = "vstest"`, the default output type is `"Library"`.

Visual Basic and F# groups automatically use the full SDK. For F#, include the SDK's implicit `FSharp.Core` package in the contract's `package_lock`. Groups containing F# build their dependencies together so the compiler can use implementation assemblies for inlining. Groups with a package lock also build their dependencies together when they contain Visual Basic or multi-targeted projects.

#### Multiple target frameworks

For a project with `TargetFrameworks`, pass `frameworks = ["net11.0", "net10.0"]` to `msbuild_library`, `msbuild_binary` or `msbuild_test`. The graph builds every listed framework. The layout, launcher or test selects the first by default. Set `framework = "net10.0"` on the macro to select a different output. Leave the contract's framework override unset.

On `msbuild_project_group`, use either `framework` or `frameworks` as the default. To override it for individual projects, set `project_frameworks = {"Library/Library.csproj": ["net11.0", "net10.0"]}`. You can omit the default if the mapping covers every project.

Declare sources and direct dependencies for all inner builds. Each multi-targeted project needs the same assembly name and output type across frameworks, with the default output directories. A multi-targeted dependency in a separate split build must provide a matching framework for its consumer.

#### Separate Bazel packages

In a subpackage, each project macro creates a private `<name>_contract` by default. Use package-relative paths for `project`, file labels for sources and target labels for direct project dependencies. Export shared files from their owning package, for example `exports_files(["global.json"])` at the root.

```starlark
# Library/BUILD.bazel
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_library")

msbuild_library(
    name = "library",
    srcs = ["Message.cs"],
    framework = "net11.0",
    project = "Library.csproj",
    shared_srcs = ["//:global.json"],
    visibility = ["//App:__pkg__"],
)

# App/BUILD.bazel
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_binary")

msbuild_binary(
    name = "app",
    srcs = ["Program.cs"],
    framework = "net11.0",
    project = "App.csproj",
    shared_srcs = ["//:global.json"],
    deps = ["//Library:library"],
)
```

Run `//App:app`. To allow a test project in `//Tests` to depend on the app, give the app `visibility = ["//Tests:__pkg__"]`. Each project's visibility also applies to its group and graph. As in the root package, `testonly` applies to the exposed target only. To customize Sync, pass `contract` explicitly and declare an `msbuild_contract` that includes the project's group.

Lower-level `msbuild_project_group` and `msbuild_contract` declarations use workspace-relative project paths, such as `Library/Library.csproj`. Commands that publish generated files still require the root package.

### Automatic qualification

For package-free C# projects using `Microsoft.NET.Sdk` or `Microsoft.NET.Sdk.Web`, an ordinary `msbuild_contract` tracks `.cs` paths without reading source contents during Sync. Build, Pack and Publish still read the contents. This optimization applies to snapshots containing only `.csproj`, `.cs` and optional `global.json` files. Project files may declare literal properties of any name and simple `Compile` and `ProjectReference` items. Conditions, expressions, authored imports, tasks and targets are excluded.

Declaring imports such as `Directory.Build.props` in the snapshot triggers full qualification. Set `full_sync = True` on `msbuild_contract` to read source contents and run offline Restore and reference qualification for other project shapes. NativeAOT also requires `managed_sdk = False` on `msbuild_graph` and any required packages in the lock. Custom build logic still requires explicit `mappings`.

Other contracts and Sync targets with a source snapshot or package inventory run offline Restore and qualify references. Without either input, `msbuild_sync` evaluates the projects only.

Common sync/contract attributes: `configuration` (default `"Release"`), `framework`, `package_lock`, `package_locks`, `package_inputs`, `mappings`, `inputs`, `build_inputs`, `bindings`.

Use `msbuild_contract(name = "contract", groups = [":app", ":tests"])` to share a dependency such as `:lib` across roots. Building `//:contract` prepares both roots. Use `--output_groups=group_contract_<name>` for one group or `--output_groups=+group_contracts` for all reachable groups. Each group has its own JSON file and sees only its declared dependencies. Set `group` on each `msbuild_graph` when the contract has multiple roots. For a single root, `group = ":app"` on the contract remains shorthand for `groups = [":app"]`.

## Graph builds, launchers, tests, and outputs

### `msbuild_graph`

| Option | Default behavior |
| --- | --- |
| `managed_sdk` | Use managed SDK components for C# contracts. Raw JSON uses the full SDK. NativeAOT requires the full SDK. |
| `cache_restore` | Cache offline Restore for eligible locked graphs, groups and partitions on POSIX. |
| `split_outputs` | Publish individual outputs on eligible plain C# groups and generated builds. Ordinary contracts and locked groups publish one workspace. Splitting a locked group requires a reviewed reference boundary and explicit `True`. |

Set an option to `False` to disable it. Explicit `True` requires compatible inputs. Supply `srcs` for raw JSON. A [build-time contract](getting-started.md#option-b-build-time-contracts-no-checked-in-generated-files) already supplies its source files and default package lock. If repeated, both must match the contract.

For a synchronized Traversal graph, use `app_graph(name = "pack", target = "Pack", partitions = "auto", split_outputs = True)`. The same options work with `Build` and `Publish`. Eligible C# projects own their outputs. Nested `dirs.proj` files and multi-target outer builds add no separate output partitions. When a reference changes global properties or a dependency needs multiple configurations across partitions, the planner keeps the graph together. Request `--output_groups=workspace` to materialize the combined tree.

For a split Build, list direct dependency builds in `external_projects`. Groups can share a contract or use separate contracts with the same declared dependency groups, SDK, configuration, framework override, package lock and Sync evaluation inputs. The groups supply their sources. Use `executable_projects` for `Exe` and `winexe_projects` for `WinExe`. Tests can reference an executable group that produces a reference assembly and standard symbols.

```starlark
msbuild_graph(
    name = "lib_build",
    contract = ":contract",
    group = ":lib",
    split_outputs = True,
)

msbuild_graph(
    name = "app_build",
    contract = ":contract",
    group = ":app",
    external_projects = [":lib_build"],
    split_outputs = True,
    output_layouts = ["App/App.csproj"],  # optional subset on split grouped builds
)
```

Use a whole graph for tool bindings and mapped inputs. Supply a JSON file or an ordinary `msbuild_contract` target.

```starlark
msbuild_graph(
    name = "custom_build",
    contract = "graph.generated.json",
    srcs = SOURCES,
    target = "Build",             # "Build" | "Pack" | "Publish" | "DesignTimeBuild"
    bindings = [":my_tool"],
    input_paths = {":gen": "App/Generated.cs"},
    env = {"MY_VAR": "1"},        # supports select()
    args = ["-p:MyProp=1"],       # MSBuild property args; supports select()
)
```

For a whole-graph Build with a synchronized package lock on POSIX, omit `bindings` and `input_paths` to enable [Restore caching](concepts.md#restore-caching-cache_restore).

```starlark
msbuild_graph(
    name = "locked_build",
    contract = "graph.generated.json",
    srcs = SOURCES,
    package_lock = "@nuget//:packages",
    cache_restore = True,
)
```

Output groups: `+diagnostics` (`report.json`, plus `report.binlog` when `debug_binlog = True`), `+intermediates` (with `retain_intermediates = True`), `+workspace` (on split graphs), `+runner`.

### `msbuild_graph_binary` and `msbuild_graph_test`

Select a `project` from a `Build` or `Publish` graph. Set `framework` when the project targets multiple frameworks. For an ordinary `msbuild_contract`, binaries, tests and single-project layouts read the evaluated assembly name and directory from the contract at execution time.

Generated and split group graphs validate configured projects during analysis. Use split Build outputs for `native_runfiles` and `msbuild_graph_output(project = ...)`. For graphs without project metadata, binaries and tests also accept an explicit workspace-relative `assembly` path instead of `project`.

```starlark
msbuild_graph_binary(name = "app", graph = ":graph", project = "App/App.csproj")

msbuild_graph_test(
    name = "tests",
    graph = ":graph",
    project = "Tests/Tests.csproj",
    test_protocol = "vstest",     # "executable" (default) | "mtp" | "vstest"
    test_adapters = {"@nuget//:xunit.runner.visualstudio__4.0.2": "build/net8.0"},
    test_coverage = "coverlet",
    test_coverage_collector = {"@nuget//:coverlet.collector__10.1.1": "build/netstandard2.0"},
    shard_count = 3,
)
```

- **NuGet labels:** use `@nuget//:<id>__<version>` with the lowercase package ID and version from `nuget.lock.json`.
- **VSTest runner:** omit `test_runner` to use the registered SDK's `vstest.console.dll` automatically, or pass `{package_label: "relative/path/vstest.console.dll"}`.
- **Test options:** `expected_exit_code` (0–255, `executable` only), `test_settings` / `test_settings_output`, `test_working_directory`, `test_output_dirs`, `test_filter_argument` (MTP), `allow_empty_tests`, `data_paths`, `env`, `runtime_host`, `native_runfiles` (`True`/`False`, default automatic read-only runfiles on eligible POSIX binaries/executable tests).
- **Coverage:** run `bazel coverage //:tests --combined_report=lcov` (`bazel-out/_coverage/_coverage_report.dat`).

### Layouts, outputs, packages, and tools

| Rule | Purpose |
| --- | --- |
| `msbuild_graph_layout` | Export one project's runtime directory (`project` + optional `framework`) or merge multiple (`projects = {"App/App.csproj|net11.0": "."}`). |
| `msbuild_graph_output` | Export a single file/directory by `path` (or `project` + `artifact = "implementation" \| "reference" \| "symbols"`, or `intermediate = True`). |
| `msbuild_nuget_package` | Validate/extract a source `.nupkg` (requires `archive_sha256` & `content_hash`) or Pack-generated `.nupkg` (auto-detected). |
| `msbuild_package_lock` | Assemble a closed `MSBuildPackageLockInfo` from `msbuild_nuget_package` targets. |
| `msbuild_tool` | Bind a `layout` + `entry_point` directly to an MSBuild `property_name` (`MSBuildBindingInfo`) for `bindings = [...]`. |
| `msbuild_layout`, `msbuild_runtime`, `msbuild_runtime_layout` | Compose custom file/runtime layouts and declare execution hosts (`runtime_host`). |
| `msbuild_sdk`, `msbuild_native_tools` | Wrap custom SDK layouts or Native AOT helper binaries as Bazel toolchains. |

### Providers

See [Starlark provider compatibility](providers.md) for the supported fields, optional values and a downstream rule example.

## Inspect a workspace (`msbuild_inspect`)

Run the inspector once per trusted workspace. It evaluates projects with MSBuild in a temporary workspace without Restore or target execution. Only the requested report is written to the workspace.

```sh
bazel run @rules_msbuild//tools/ProjectSync:inspect -- --output inspection.json --exclude vendor
```

A generator can invoke the same executable with `<workspace> --output <file>` using its Bazel runfiles. Relative output paths use the workspace root. Repeat `--exclude` for workspace-relative paths or MSBuild globs. The default configuration is `Release`.

The JSON `directories` map groups projects by workspace-relative directory (`""` for the root). Entries include evaluated direct `projectReferences`, `ownedSources`, `sharedSources`, output metadata and locked test adapter labels. If any selected project reports `requiresFullSync`, set `full_sync = True` on its contract. Check `diagnostics` before generating rules. Individual project errors leave other entries available. Evaluation covers the outer build of multi-targeted projects.

The source lists include files found by supported `Exists` and `GetPathOfFileAbove` probes in projects and imported files. An `unsupported-probe` diagnostic identifies a probe that cannot be represented as a group input, including a missing or excluded marker file. Use a whole graph when a selected project reports `requiresWholeGraph`, for example for NativeAOT or wildcard project references.

For Traversal, pass `--sdk-archive /absolute/path/to/microsoft.build.traversal.4.1.82.nupkg` or load `msbuild_inspect` from `@rules_msbuild//msbuild:defs.bzl` and set `sdk_packages = ["@nuget//:microsoft.build.traversal__4.1.82"]` to supply the locked SDK offline. Traversal entries report the references selected by MSBuild, including conditions and exclusions.

## Build flags

| Flag | Type / Default | Purpose |
| --- | --- | --- |
| `--@rules_msbuild//msbuild:native_helpers` | `bool` (`true`) | Allow [compatible released Native AOT helpers](advanced.md#custom-toolchains-and-cross-os-execution). Set `false` to force managed fallback for release bindings. |
| `--@rules_msbuild//msbuild:sandbox_inputs` | `bool` (`false`) | Enable direct local Bazel symlink-sandbox reads for eligible partitioned builds. Package-free C# groups with disjoint project folders and compile membership can also use direct reads with explicit `cache_restore = True`. Inferred group Restore keeps staging to allow fallback. |
| `--@rules_msbuild//msbuild:single_node` | `bool` (`false`) | Restrict MSBuild to one in-process node (`-m:1`); also auto-enabled by platform constraint `@rules_msbuild//msbuild:restricted_ipc`. |
| `--@rules_msbuild//msbuild:env` | repeatable `K=V` | Pass environment variables to graph Build and Restore actions (rejects reserved isolation/determinism keys such as `DOTNET_ROOT`, `TZ`, `LANG`, `Deterministic`). |
| `--@rules_msbuild//msbuild:args` | repeatable string | Pass MSBuild property arguments (e.g. `-p:Foo=Bar`) to graph Build and Restore actions. |
