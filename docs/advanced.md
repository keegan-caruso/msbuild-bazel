# Advanced workflows

## Source-built SDKs and standalone runtimes

Choose a Debian 13 ARM64 worker image (`//containers`) for the workload. Register the appropriate execution platform in `MODULE.bazel`:

```starlark
register_execution_platforms("@rules_msbuild//msbuild/source_native:source_build_platform")
```

| Platform in `@rules_msbuild//msbuild/source_native` | Worker image (`//containers`) | Capability |
| --- | --- | --- |
| `managed_graph_platform` | `managed_graph_worker` | Managed MSBuild graphs without a shell |
| `managed_test_platform` | `managed_test_worker` | Managed graphs and Linux tests using Bazel’s test setup script |
| `native_runtime_platform` | `native_runtime_worker` | Standalone native CoreCLR/host builds |
| `source_build_platform` | `source_build_worker` | Full and component VMR SDK builds |

For remote Linux tests, select `managed_test_platform` as both the target (`--platforms`) and execution platform (`--extra_execution_platforms`). The executor must route `rules-msbuild-worker=managed_test_worker` to the corresponding image.

### Source-built .NET 11 SDK

```starlark
dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
dotnet.sdk(name = "dotnet", version = "11.0.101", source = True, components = True, split_fsharp = True)
use_repo(dotnet, "dotnet")
register_toolchains("@dotnet//:all")
```

Set `runtime = "standalone"` on `dotnet.sdk` to pair either a downloaded or component-built compiler with standalone CoreCLR 11.0.1 packs. See [examples/source-sdk-app](../examples/source-sdk-app/README.md) and [examples/runtime-packs](../examples/runtime-packs/README.md).

### Standalone CoreCLR and ASP.NET Core runtimes

```starlark
dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
dotnet.runtime(name = "app_runtime", version = "11.0.1", kind = "coreclr", source = True)
# Or ASP.NET Core standalone:
# dotnet.runtime(name = "dotnet", version = "11.0.1", kind = "aspnetcore-standalone", source = True)
use_repo(dotnet, "app_runtime")
```

Pass `runtime_host = "@app_runtime//:runtime"` to binaries and tests. See [examples/standalone-runtime-11](../examples/standalone-runtime-11/README.md) and [examples/standalone-aspnet-11](../examples/standalone-aspnet-11/README.md).

## Custom toolchains and cross-OS execution

- **Custom SDKs:** Wrap a verified archive or Bazel-produced layout with `msbuild_sdk` and register `<name>_registered` and `<name>_runtime_registered`. Host-path SDK repositories are unsupported.
- **Cross-OS builds:** Include both worker and target RIDs in `dotnet.sdk(platforms = ["linux-arm64", "osx-arm64"])` and register `@dotnet//:all`. The worker SDK runs actions; the target SDK supplies target launchers and `dotnet`.
- **Restricted IPC:** Add `@rules_msbuild//msbuild:restricted_ipc` to a `platform` when an executor blocks local MSBuild worker pipes (or pass `--@rules_msbuild//msbuild:single_node=true`).

## Reviewed mappings (`mappings.json`)

Pass `mappings = "mappings.json"` to `msbuild_contract` / `msbuild_sync` for projects with custom targets, tasks, or dynamic globs. Top-level sections: `projectDefaults` (graph-wide `properties`), `projects` (keyed by project path), `frameworkOverrides`, and `entryProperties`.

| Field | Use |
| --- | --- |
| `documents`, `inputItems`, `evaluationItems` | Attest custom target/task files (with SHA-256) and extra reads |
| `inputDirectories`, `temporaryDirectories`, `outputFiles` | Input trees, private scratch dirs, explicit owned products |
| `preparedRestore`, `restoreInputs`, `restoreOutputs` | Explicit Restore contract |
| `referenceBoundary`, `implementationDependencies`, `compilerReferences`, `dependencyCopies` | Qualified compiler/runtime boundaries |
| `compileGlobs` | Reviewed dynamic C# Compile globs (`*.cs`, `**/*.cs`) without resync |
| `partitioning` | Automatic partition tuning (`parallelism`, `maxPartitions`, `maxProjectsPerPartition`, `pinnedGroups`, optional `profile`) |

For custom MSBuild tasks or native generators, bind complete layouts via `msbuild_graph_layout` / `msbuild_layout` → `msbuild_tool(..., property_name = "MyTool")` and pass `bindings = [":my_tool"]` to contract/sync and graph.

## Experimental C++/CLI helpers (Windows x64)

For trusted WPF graphs with a managed entry, map `.vcxproj` owners in `cppCliHelpers` (`project`, `sha256`, `targetFramework`, `runtimeIdentifier`) to generated helper projects under `obj` (`CppCliSupport/CppClrSupport_NAME.csproj` or `CppSupport/CppSupport_NAME.csproj`). Bind MSVC, Windows SDK, `PbtDir`, `IjwHostSourcePath`, and `DesktopGraphHost` layouts via `msbuild_tool`. See [tests/graph_build/upstream/desktop11.md](../tests/graph_build/upstream/desktop11.md).

## Editor snapshots, Debug watch, and profiling

- **Editor export:** `app_graph(name = "editor", target = "DesignTimeBuild")` writes compiler inputs for single-framework C# projects to `bazel-bin/editor.graph/report.json`. See [examples/graph-editor](../examples/graph-editor/README.md).
- **Local Debug source paths:** `app_graph(name = "graph", debug_source_root = "/absolute/checkout")` stamps local paths into Debug PDBs for `dotnet watch` hot reload (requires `Debug` configuration and ordinary fresh Build; incompatible with `cache_restore` or coverage).
- **Bazel profiling:** Run `bazel build //:app --profile=trace.json --execution_log_compact_file=actions.bin` and inspect `MSBuildSyncPrepare`, `MSBuildGraphRestore`, and `MSBuildGraph` in Perfetto or `chrome://tracing`.

## Remote caching and execution

Configure any standard Bazel AC/CAS endpoint:

```sh
bazel build //:app --remote_cache=http://cache:9090 --remote_download_outputs=all
# Read-only consumer:
bazel build //:app --remote_cache=http://cache:9090 --remote_upload_local_results=false
```

Start a new remote cache epoch after rules, SDK, or worker-image upgrades. For remote execution, route actions to the Debian 13 ARM64 worker platforms using `rules-msbuild-worker` and `rules-msbuild-lock` execution properties.
