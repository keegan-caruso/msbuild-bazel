# Advanced workflows

## Source-built SDKs and standalone runtimes

The [source build extension](https://github.com/keegan-caruso/msbuild-bazel-source) is maintained in a separate private repository. To migrate a source build, declare both modules in your root `MODULE.bazel` and load `dotnet_source` from `@rules_msbuild_source//msbuild/source_sdk:extensions.bzl`. Follow the [SDK example](https://github.com/keegan-caruso/msbuild-bazel-source/blob/main/examples/source-sdk-app/MODULE.bazel) for the core pin, toolchain hub and worker platform. Downloaded toolchains continue to use the [core extension](reference.md#dotnetsdk).

## Custom toolchains and cross-OS execution

Bazel builds `ArtifactTools.dll` from source with the execution SDK; launchers use the target runtime.

- **Custom SDKs:** Wrap a verified archive or Bazel layout with `msbuild_sdk` and register `<name>_registered` and `<name>_runtime_registered`. Host-path SDK repos are unsupported.
- **Cross-OS builds:** List both worker and target RIDs in `dotnet.sdk(platforms = ["linux-arm64", "osx-arm64"])`. Linux ARM64 → macOS ARM64 portable executables automatically pull the matching macOS native apphost template (set `DOTNET_ROOT` or install the runtime to run directly).
- **Restricted IPC:** Add `@rules_msbuild//msbuild:restricted_ipc` to a `platform` (or pass `--@rules_msbuild//msbuild:single_node=true`) when worker pipes are blocked.

## Reviewed mappings (`mappings.json`)

Pass `mappings = "mappings.json"` to `msbuild_contract` / `msbuild_sync` for custom targets, tasks, or dynamic globs. Top-level keys: `projectDefaults`, `projects`, `frameworkOverrides`, `entryProperties`.

| Field | Use |
| --- | --- |
| `documents`, `inputItems`, `evaluationItems` | Attest custom target/task files (with SHA-256) and extra reads |
| `inputDirectories`, `temporaryDirectories`, `outputFiles` | Input trees, private scratch dirs, explicit owned products |
| `preparedRestore`, `restoreInputs`, `restoreOutputs` | Explicit Restore contract |
| `referenceBoundary`, `implementationDependencies`, `compilerReferences`, `dependencyCopies` | Qualified compiler/runtime boundaries |
| `compileGlobs` | Reviewed dynamic C# Compile globs (`*.cs`, `**/*.cs`) without resync |
| `partitioning` | Automatic partition tuning (`parallelism`, `maxPartitions`, `maxProjectsPerPartition`, `pinnedGroups`, `profile`) |

Bind custom MSBuild tasks or native generators via `msbuild_tool(..., property_name = "MyTool")` and pass `bindings = [":my_tool"]`. For experimental Windows x64 C++/CLI WPF helpers (`cppCliHelpers`), see [tests/graph_build/upstream/desktop11.md](../tests/graph_build/upstream/desktop11.md).

## Editor snapshots, Debug watch, profiling, and RBE

- **Editor export:** `app_graph(name = "editor", target = "DesignTimeBuild")` writes `bazel-bin/editor.graph/report.json` (see [examples/graph-editor](../examples/graph-editor/README.md)).
- **Local Debug watch:** `app_graph(name = "graph", debug_source_root = "/abs/checkout")` stamps local paths into Debug PDBs for `dotnet watch` (requires `Debug` + ordinary Build; incompatible with `cache_restore` or coverage).
- **Bazel profiling:** `--profile=trace.json --execution_log_compact_file=actions.bin` (inspect `MSBuildSyncPrepare`, `MSBuildGraphRestore`, `MSBuildGraph`).
- **Remote cache & RBE:** Use standard Bazel `--remote_cache` / `--remote_upload_local_results=false`. Start a new cache epoch after rules, SDK, or worker-image upgrades. Route RBE workers by all three execution properties: `rules-msbuild-worker`, `rules-msbuild-arch` (`amd64`/`arm64`), and `rules-msbuild-lock` (manifest digest).
