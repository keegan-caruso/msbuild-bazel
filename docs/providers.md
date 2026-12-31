# Starlark provider compatibility

Load these seven providers from `@rules_msbuild//msbuild:defs.bzl`. Downstream rules can require them on label attributes and read the fields below from targets produced by the public rules. Fields may be added. The compatibility guarantee covers the listed names, types, meanings and optional values. It excludes constructing replacement providers, inspecting unlisted fields, and relying on action names, output paths or depset ordering.

## Graphs and layouts

`msbuild_graph` and generated graph targets expose `MSBuildGraphInfo`.

| Field | Value |
| --- | --- |
| `target` | Requested MSBuild target string, such as `Build` or `Publish`. |
| `contract` | JSON contract `File` for this graph. It may be generated or scoped to a project selection. |
| `directory` | Workspace tree `File`, or `None` when a split graph omits the complete workspace. Requesting this tree can trigger composition of split outputs. |
| `intermediates` | Intermediate tree `File` when exported, otherwise `None`. |
| `projects` | Dictionary of analysis-time outputs. Each `project path\|framework` key maps to a list of three strings, the relative output directory, assembly filename and output kind. May be empty when selection occurs at execution time. |
| `dotnet`, `sdk` | Execution host `File` and declared SDK `depset` of files. These describe the execution SDK, which may differ from the application runtime. |

To forward a graph's contract from a downstream `.bzl` rule, use the declared file directly.

```starlark
load("@rules_msbuild//msbuild:defs.bzl", "MSBuildGraphInfo")

def _contract_file(ctx):
    graph = ctx.attr.graph[MSBuildGraphInfo]
    return [DefaultInfo(files = depset([graph.contract]))]

contract_file = rule(
    implementation = _contract_file,
    attrs = {"graph": attr.label(mandatory = True, providers = [MSBuildGraphInfo])},
)
```

For a project layout, use [`msbuild_graph_layout`](reference.md) with `project`. To select an individual declared split artifact, use `msbuild_graph_output`. Graph boundaries, split artifact indexes, SDK identity, coverage rows and the provider connecting `msbuild_contract` to `msbuild_graph` are internal.

| Provider | Fields |
| --- | --- |
| `MSBuildLayoutInfo` from layout rules | `directory` is the complete tree `File`. Use `getattr(info, "static_files", {})` for an optional destination-to-`File` dictionary. Missing or empty means no individual file mapping is available. |
| `MSBuildBindingInfo` from `msbuild_tool` | `property_name` is the MSBuild property string. The `tool` struct has a `directory` tree `File`, a relative `entry_point` string and a `files` depset of action inputs. |

## Packages

| Provider | Fields |
| --- | --- |
| `MSBuildPackageInfo` from `msbuild_nuget_package` | `id` and `version` are strings. `directory` is the extracted package tree `File`. `files` and `archives` are depsets of extracted trees and archive files, respectively, including transitive dependencies. |
| `MSBuildPackageLockInfo` from `msbuild_package_lock` or a NuGet inventory | `files` and `archives` are the corresponding depsets for the entire inventory. Either can be empty. |

Forward depsets as transitive inputs. Package rows, staging paths, validation receipts and archive lookup indexes are internal.

## Runtime hosts and products

`msbuild_runtime` and SDK runtime targets expose `MSBuildRuntimeInfo` and `MSBuildProductInfo`. A runtime layout also exposes its product identity.

| Runtime field | Value |
| --- | --- |
| `directory`, `entry_point` | Runtime tree `File` and host path string relative to that tree. |
| `files`, `environment` | Depset of runtime files including the tree and runtime data, and a string-to-string environment dictionary. |
| `launch_mode` | `"dotnet"` or `"corerun"`. |
| `version`, `runtime_identifier` | Runtime version and platform strings. Either may be empty for a custom runtime. |
| `product` | The target's `MSBuildProductInfo`. Runfiles host selection is internal. |

| Product field | Value |
| --- | --- |
| `runtime_version`, `runtime_identifier` | Runtime version and platform strings, empty if unspecified. |
| `frameworks` | List of declared shared framework names, possibly empty. |
| `sdk_version` | SDK version string or `None` for a runtime-only product. |
| `source_revision`, `integrity` | Source revision or archive integrity string. Each is `None` when unspecified. Custom runtime layouts forward the `sourceCommit` provenance value unchanged. Only string or null revisions are covered. |
| `signed`, `ready_to_run` | Boolean claims. `None` means unknown, including when component claims disagree. |
