# Advanced workflows

## Source-built SDKs and standalone runtimes

Choose the [Debian 13 image](support.md#debian-13-worker-images) for your workload and register the matching execution platform from `@rules_msbuild//msbuild/source_native`. Each tier includes the tools of the preceding tiers.

| Worker image in `//containers` | x64 platform | ARM64 platform |
| --- | --- | --- |
| `managed_graph_worker` | `managed_graph_x64_platform` | `managed_graph_platform` |
| `managed_test_worker` | `managed_test_x64_platform` | `managed_test_platform` |
| `native_runtime_worker` | `native_runtime_x64_platform` | `native_runtime_platform` |
| `source_build_worker` | `source_build_x64_platform` | `source_build_platform` |

For remote Linux tests, select the matching managed test platform for both `--platforms` and `--extra_execution_platforms`.

### Source-built .NET 11 SDK

Source-build platforms request `rules-msbuild-worker=source_build_worker_v2` and one execution slot (`cpu_count=1`). The image labels are unchanged. Each action needs a private, disk-backed `/tmp`. The SDK builds under `/tmp/rules-msbuild-vmr` because native binaries and F# debug information can record absolute paths. See the [NativeLink worker setup](../infra/azure/rbe/README.md#run-sdk-workers).

Choose one RID per source declaration. The examples below use x64. For ARM64 use `platforms = ["linux-arm64"]` and the ARM64 platform from the table.

```starlark
dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
register_execution_platforms("@rules_msbuild//msbuild/source_native:source_build_x64_platform")
dotnet.sdk(version = "11.0.101", platforms = ["linux-x64"], source = True, components = True, split_fsharp = True)
```

Set `runtime = "standalone"` on `dotnet.sdk` to pair either a downloaded or component-built compiler with standalone CoreCLR 11.0.1 packs. See [examples/source-sdk-app](../examples/source-sdk-app/README.md) and [examples/runtime-packs](../examples/runtime-packs/README.md).

### Testing and distributing an SDK candidate

Keep the ordinary SDK pinned while testing a source build. In `MODULE.bazel`, register the matching worker as above and declare both SDKs. Export `releases.json` from the root BUILD file. For the first build, omit `releases_json` to use the Microsoft release until your CI artifact is available.

```starlark
dotnet.sdk(version = "11.0.101", platforms = ["linux-x64"], releases_json = "//:releases.json")
dotnet.sdk(
    name = "candidate",
    version = "11.0.101",
    platforms = ["linux-x64"],
    register = False,
    source = True,
    components = True,
    split_fsharp = True,
)
use_repo(dotnet, "candidate")
```

The producer always bootstraps with its own checksum-pinned Microsoft SDK. Build one stage and its dependencies with `@candidate//:component_runtime`, `@candidate//:component_compiler`, `@candidate//:component_aspnetcore` or, with `split_fsharp = True`, `@candidate//:component_fsharp`. With component builds, the SDK assembly stage builds WindowsDesktop. WinForms and WPF remain compiler inputs because Roslyn depends on them. The compiler test runs the assembled C# compiler against a syntax error and reports its assembly hash.

Set `CANDIDATE_BASE` to a separate absolute Bazel output directory. Use it for all candidate commands to preserve the ordinary graph's local action cache.

```sh
bazelisk --output_base="$CANDIDATE_BASE" build @candidate//:component_compiler
bazelisk --output_base="$CANDIDATE_BASE" build @candidate//:layout
bazelisk --output_base="$CANDIDATE_BASE" test @candidate//:compiler_test --test_output=all
bazelisk --output_base="$CANDIDATE_BASE" test //:tests --extra_toolchains=@candidate//:sdk_registered
```

The last command selects the candidate compiler for the whole invocation and keeps the registered runtime. Run ordinary targets separately without the override.

To stage a complete SDK for CI publication, supply an immutable HTTPS directory per build and RID and a new local directory.

```sh
bazelisk --output_base="$CANDIDATE_BASE" run @candidate//:distribution -- "$ARTIFACT_BASE_URL" "$OUTPUT_DIR"
```

Upload the staged tarball and `releases.json` using your CI credentials. Keep credentials out of the URL. Review the published manifest and commit it in the consumer. Bazel verifies the archive against its SHA-512 hash, including when a new build keeps the same SDK version.

### Testing a runtime edit with a stable SDK

Keep the ordinary SDK registered for compilation and reference packs. For the [experimental System.Native runtime](../tests/source_sdk/README.md#experimental-systemnative-runtime), select the matching Linux x64 or ARM64 RID in both rules.

```starlark
load("@rules_msbuild//msbuild/source_sdk:runtime_views.bzl", "source_runtime_views")

source_runtime_views(
    name = "edited",
    layout = ":candidate_runtime",
    rid = "linux-x64",
    native_libraries = ["libSystem.Native.so"],
)
```

Set `runtime_host = ":edited_core"` on a framework-dependent test, or use `":edited_aspnetcore"` for both shared frameworks. To override just the execution runtime across a test invocation, use `bazelisk test //:tests --extra_toolchains=//:edited_core_registered`. The projected hosts exclude SDK tools, packs and templates.

For a component test that runs on the stable host, declare `data_paths = {":edited_libSystem.Native.so": "probe/libSystem.Native.so"}`. Load that exact file under `AppContext.BaseDirectory` and declare any additional dynamically loaded files. A bare library name can resolve to the host's copy. The worker image still supplies system dependencies.

### Standalone CoreCLR and ASP.NET Core runtimes

```starlark
dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
register_execution_platforms("@rules_msbuild//msbuild/source_native:native_runtime_x64_platform")
dotnet.runtime(name = "app_runtime", version = "11.0.1", kind = "coreclr", platforms = ["linux-x64"], source = True)
use_repo(dotnet, "app_runtime")
```

For ASP.NET Core, set `kind = "aspnetcore-standalone"` and register the runtime and pack SDK toolchains as shown in the ASP.NET Core example. Pass `runtime_host = "@app_runtime//:runtime"` to binaries and tests. See [examples/standalone-runtime-11](../examples/standalone-runtime-11/README.md) and [examples/standalone-aspnet-11](../examples/standalone-aspnet-11/README.md).

## Custom toolchains and cross-OS execution

On Linux the released Native AOT helpers require a platform advertising glibc 2.34 or newer. The Debian platforms above declare this automatically. For local builds add `bazel_dep(name = "platforms_contrib", version = "1.0.0-alpha.0")` to your root `MODULE.bazel` and set `common --host_platform=@platforms_contrib//host:generic` in `.bazelrc` to detect host libc.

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
