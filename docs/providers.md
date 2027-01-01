# Starlark provider compatibility

Load these seven providers from `@rules_msbuild//msbuild:defs.bzl`. Downstream rules may require them on label attributes and read the listed fields. Fields may be added; constructing replacement providers, inspecting unlisted fields, or relying on action names, output paths, or depset ordering is unsupported. All unlisted fields and internal helper providers (including the `msbuild_contract` → `msbuild_graph` provider) are internal.

## Graphs and layouts

`msbuild_graph` and generated graph targets expose `MSBuildGraphInfo`. For a project layout use [`msbuild_graph_layout`](reference.md#layouts-outputs-packages-and-tools); for an individual split artifact use `msbuild_graph_output`.

| Field | Value |
| --- | --- |
| `target` | Requested MSBuild target string (`Build`, `Publish`, etc.). |
| `contract` | JSON contract `File` (generated or scoped). |
| `directory` | Workspace tree `File`, or `None` on split graphs without a full workspace (requesting may compose split outputs). |
| `intermediates` | Intermediate tree `File` when exported, else `None`. |
| `projects` | Dict of `project path\|framework` → `[relative_output_dir, assembly_filename, output_kind]`; may be empty for execution-time selection. |
| `dotnet`, `sdk` | Execution host `File` and declared execution SDK `depset` (may differ from application runtime). |

| Provider | Fields |
| --- | --- |
| `MSBuildLayoutInfo` | `directory`: complete tree `File`. Optional `getattr(info, "static_files", {})`: destination → `File` dict. |
| `MSBuildBindingInfo` (`msbuild_tool`) | `property_name`: MSBuild property string; `tool`: struct with `directory` tree `File`, relative `entry_point` string, and `files` depset. |

## Packages

Forward depsets as transitive inputs.

| Provider | Fields |
| --- | --- |
| `MSBuildPackageInfo` (`msbuild_nuget_package`) | `id`, `version` strings; `directory` extracted tree `File`; `files` and `archives` depsets (including transitive deps). |
| `MSBuildPackageLockInfo` (`msbuild_package_lock` / NuGet inventory) | `files` and `archives` depsets for the full inventory (either may be empty). |

## Runtime hosts and products

`msbuild_runtime`, SDK runtime targets, and runtime layouts expose `MSBuildRuntimeInfo` and/or `MSBuildProductInfo`.

| `MSBuildRuntimeInfo` field | Value |
| --- | --- |
| `directory`, `entry_point` | Runtime tree `File` and host path relative to that tree. |
| `files`, `environment` | Runtime files `depset` and `str` → `str` env dict. |
| `launch_mode` | `"dotnet"` or `"corerun"`. |
| `version`, `runtime_identifier` | Runtime version and RID strings (may be empty for custom runtimes). |
| `product` | Target's `MSBuildProductInfo`. |

| `MSBuildProductInfo` field | Value |
| --- | --- |
| `runtime_version`, `runtime_identifier` | Runtime version and RID strings (empty if unspecified). |
| `frameworks` | List of declared shared framework names (possibly empty). |
| `sdk_version` | SDK version string, or `None` for runtime-only products. |
| `source_revision`, `integrity` | Source revision or integrity string, or `None` (custom layouts forward `sourceCommit` unchanged; string or null only). |
| `signed`, `ready_to_run` | Boolean claims, or `None` when unknown or conflicting. |
