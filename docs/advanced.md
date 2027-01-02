# Advanced workflows

## Source-built SDKs and standalone runtimes

Register the execution platform matching your [Debian 13 worker image](support.md#debian-13-arm64-worker-images) from `@rules_msbuild//msbuild/source_native`. For remote Linux tests, pass the matching `managed_test_*` platform to both `--platforms` and `--extra_execution_platforms`.

### Source-built .NET 11 SDK

Source-build platforms request `rules-msbuild-worker=source_build_worker_v2`, `cpu_count=1`, and a private disk-backed `/tmp`. Independent stages use distinct stable directories. Actions sharing an embedded path wait for its current owner. See [NativeLink worker setup](../infra/azure/rbe/README.md#run-sdk-workers). Choose one RID per declaration (`linux-x64` or `linux-arm64`):

```starlark
dotnet_source = use_extension("@rules_msbuild//msbuild/source_sdk:extensions.bzl", "dotnet_source")
register_execution_platforms("@rules_msbuild//msbuild/source_native:source_build_x64_platform")
dotnet_source.sdk(version = "11.0.101", platforms = ["linux-x64"], components = True, split_fsharp = True)
use_repo(dotnet_source, "dotnet", "dotnet_source_toolchains")
register_toolchains("@dotnet_source_toolchains//:all")
```

Set `runtime = "standalone"` to pair the compiler with standalone CoreCLR 11.0.1 packs. For a downloaded compiler, also set `source = False` and omit the component options. See [examples/source-sdk-app](../examples/source-sdk-app/README.md) and [examples/runtime-packs](../examples/runtime-packs/README.md).

### Testing and distributing an SDK candidate

Keep the ordinary SDK registered and declare a `register = False` source candidate alongside it (export `releases.json` from the root `BUILD.bazel`; omit `releases_json` until a CI manifest exists):

```starlark
dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
dotnet.sdk(version = "11.0.101", platforms = ["linux-x64"], releases_json = "//:releases.json")
dotnet_source = use_extension("@rules_msbuild//msbuild/source_sdk:extensions.bzl", "dotnet_source")
dotnet_source.sdk(
    name = "candidate", version = "11.0.101", platforms = ["linux-x64"],
    register = False, components = True, split_fsharp = True,
)
use_repo(dotnet_source, "candidate")
```

Use a separate `--output_base="$CANDIDATE_BASE"` to preserve the ordinary action cache. Stage targets: `@candidate//:component_{runtime,compiler,aspnetcore,fsharp}`, `@candidate//:layout`, `@candidate//:compiler_test`.

```sh
bazelisk --output_base="$CANDIDATE_BASE" test //:tests --extra_toolchains=@candidate//:sdk_registered
# Stage tarball + releases.json for CI upload (immutable HTTPS dir per build/RID, no credentials in URL):
bazelisk --output_base="$CANDIDATE_BASE" run @candidate//:distribution -- "$ARTIFACT_BASE_URL" "$OUTPUT_DIR"
```

### Testing a runtime edit with a stable SDK

Keep the ordinary SDK registered for compilation and project an edited runtime layout (see [tests/source_sdk/README.md](../tests/source_sdk/README.md)):

```starlark
load("@rules_msbuild//msbuild/source_sdk:runtime_views.bzl", "source_runtime_views")

source_runtime_views(name = "edited", layout = ":candidate_runtime", rid = "linux-x64", native_libraries = ["libSystem.Native.so"])
```

For a System.Native candidate with separately declared native files, use `native_runtime_views` from the same module. It requires `NativeRuntimeInfo` and exposes only the libraries listed by the producer.

Pass `runtime_host = ":edited_core"` (or `":edited_aspnetcore"`) on tests, or override across an invocation with `--extra_toolchains=//:edited_core_registered`. For component tests on the stable host, map the file explicitly via `data_paths = {":edited_libSystem.Native.so": "probe/libSystem.Native.so"}` and load from `AppContext.BaseDirectory`.

### Standalone CoreCLR and ASP.NET Core runtimes

```starlark
dotnet_source = use_extension("@rules_msbuild//msbuild/source_sdk:extensions.bzl", "dotnet_source")
register_execution_platforms("@rules_msbuild//msbuild/source_native:native_runtime_x64_platform")
dotnet_source.runtime(name = "app_runtime", version = "11.0.1", kind = "coreclr", platforms = ["linux-x64"])
use_repo(dotnet_source, "app_runtime")
```

Use `kind = "aspnetcore-standalone"` for ASP.NET Core, and pass `runtime_host = "@app_runtime//:runtime"` to binaries/tests. See [examples/standalone-runtime-11](../examples/standalone-runtime-11/README.md) and [examples/standalone-aspnet-11](../examples/standalone-aspnet-11/README.md).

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
