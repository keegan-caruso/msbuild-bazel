# Advanced workflows

## Custom toolchains and cross-OS execution

Bazel checks build tools against the execution platform and launchers against the target platform. Older or unspecified glibc and musl-only platforms use managed helpers where a compatible SDK is available. This fallback does not provide a musl SDK.

- **Custom SDKs:** Wrap a verified archive or Bazel-produced layout with `msbuild_sdk` and register `<name>_registered` and `<name>_runtime_registered`. Host-path SDK repositories are unsupported.
- **Cross-OS builds:** Include both worker and target RIDs in `dotnet.sdk(platforms = ["linux-arm64", "osx-arm64"])`. The worker SDK runs actions; the target SDK supplies target launchers and `dotnet`.
- **Restricted IPC:** Add `@rules_msbuild//msbuild:restricted_ipc` to a `platform` when an executor blocks local MSBuild worker pipes (or pass `--@rules_msbuild//msbuild:single_node=true`).

When a Linux ARM64 worker builds a portable executable for macOS ARM64, the matching downloaded macOS SDK supplies the native apphost template. This applies to the SDK’s bundled framework. Explicit project RIDs and `UseAppHost=false` still apply. To launch the apphost directly, install the runtime or set `DOTNET_ROOT` to its directory.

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

Start a new remote cache epoch after rules, SDK, or worker-image upgrades. For remote execution, route actions by all three execution properties, `rules-msbuild-worker` (image tier), `rules-msbuild-arch` (`amd64` or `arm64`) and `rules-msbuild-lock` (shared manifest digest).
