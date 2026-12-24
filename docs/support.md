# Support and limits

## Current support matrix

Baseline: Bazel **9.3.3** and .NET SDK **11.0.100** (runtime **11.0.0**). Only the qualified scopes below are supported; see [Limits](#limits) and the section details for exact prerequisites and boundaries.

| Execution host | Downloaded SDK builds & tests | Native AOT helpers | Cache & remote execution | Source SDK & runtime | Key limits |
| --- | --- | --- | --- | --- | --- |
| **macOS ARM64** | Qualified (`acceptance.py`, `init`, MTP/VSTest, sharding, Coverlet, Avalonia, Blazor WASM, Zed/watch) | Qualified (`native-v0.1.1`) | Local & HTTP action cache | Host only for Apple Container Ubuntu ARM64 guest | No native Linux stable paths; Blazor Server rerun unrecorded post-retirement |
| **Ubuntu 26.04 ARM64** | Qualified (ordinary + Bubblewrap stable paths, `//tests/integration`, Pack/Publish) | Qualified (`native-v0.1.1`) | Local, HTTP recovery, RBE (NativeLink) | Qualified (.NET 11 VMR full & component SDK, F#/VB, standalone CoreCLR 10/11 & ASP.NET Core 11, developer packs) | Stable paths and source builds require Bubblewrap & nested namespaces; cross-host full runtime recovery open |
| **Ubuntu 26.04 x64** | Qualified (downloaded SDK quickstart; native x64 controls on 9.3.2) | Qualified (`native-v0.1.1`) | RBE & cross-VM recovery (NativeLink) | Historical SDK 10 / runtime 10.0.0 controls (Bazel 9.3.2); not a launch blocker | Whole upstream graphs, component SDK, and .NET 11 source builds unqualified |
| **Windows x64** (Server 2025) | In progress (**21/22** graph slices, 12/12 MTP/VSTest, downloaded WPF/WinForms desktop, managed desktop-from-source graphs) | Qualified (`native-v0.1.1`, requires VC++ redistributable) | Loopback RBE (Buildbarn) | Unqualified (WPF native `.vcxproj` in progress) | Bash fallback apostrophe limitation; no filesystem isolation; cross-host recovery/sharding/coverage unqualified |
| **Windows ARM64** (Win 11 Pro) | In progress (**21/22** graph slices, 12/12 MTP/VSTest, quickstart) | Unqualified (uses fallback) | Unqualified | Unqualified | Same Bash fallback apostrophe limitation; desktop & native helpers unqualified |

## Source release

The [native-v0.1.1 archives](https://github.com/keegan-caruso/msbuild-bazel/releases/tag/native-v0.1.1) remove macOS metadata from native-v0.1.0. All four public downloads passed SHA-256 verification. The twelve executables and all other payload files matched the previous release byte for byte, including executable modes.

The 0.1.0 registry bundle is a standalone Bazel registry entry for use alongside the BCR. It can be used before upstream submission. With Bazel 9.3.3 and SDK 11.0.100 on macOS ARM64, a local registry preview passed the [BCR layout smoke build](../.bcr/smoke/BUILD.bazel), the public API targets, and the downloaded-SDK quickstart application, executable test and Sync check. The consumer used a versioned dependency with no checkout override. See [release preparation](../CONTRIBUTING.md#source-releases).

## Native AOT tools

With SDK 11.0.100 and Bazel 9.3.3, the [native toolchain](api.md#native-aot-tools) passed the downloaded-SDK quickstart against the managed baseline. The fixture checks the publish inventory and hashes, runs native Tooling, compares assembly bytes including copies, tests Sync and application launches, and inspects Bazel’s execution log for direct helpers. No managed ArtifactTools bootstrap ran in the native build.

| Execution host | Assembly paths matched | Additional checks |
| --- | ---: | --- |
| macOS ARM64 | 22 | Two matching publishes with Command Line Tools. Apple linker diagnostics did not stop publication. |
| Ubuntu 26.04.1 ARM64 guest | 22 | Clang 21.1.8, two matching publishes and nine native sandboxed actions |
| Ubuntu 26.04.1 x64 | 22 | GCC 15.2, direct runtime, layout, bootstrap, graph and metadata actions |
| Windows Server 2025 x64 | 12 | PE x64 headers, MSVC 14.44 and Windows SDK 10.0.26100.0. Fresh Bazel server with missing Bash and no SDK on PATH passed application, executable test, normal and cached Sync. |

The Linux runs used revisions `78355b75` (ARM64) and `1f5f8980` (x64). Only Windows profile setup changed between them. Windows used `1f5f8980` for launcher checks. POSIX checks also exercise split runfiles by disabling the apphost and regenerating the graph. Windows ARM64 native helpers and cross-host binary reproducibility remain unqualified.

On Windows Server 2025 x64, install the Microsoft Visual C++ x64 Redistributable before setup (tested **14.44.35211.0**). At `02235ac1`, SDK 11.0.100, Bazel 9.3.3 and Python 3.13.9, both native test launchers matched the extracted `native-v0.1.0` ArtifactTools executable byte for byte. With `BAZEL_SH` set to a missing file, MTP and VSTest each passed six controls covering success, failure, filtering, empty selection, restored selection and test invalidation after editing a dependency body. Run after setup with the [fixture environment](../scripts/env.sh) and the verified Windows archive extracted outside the checkout.

```powershell
python tests/graph_build/protocols.py --native-adapter C:/native/ArtifactTools.exe
```

The combined gate checks project, SDK and runtime notices in the archive and tests the packaged toolchain via a local file URL. On macOS ARM64 this matched all 22 assembly paths. Separate probes rejected a wrong archive SHA-256 and runtime identifier. The platform checks above used loose binaries. No GitHub release upload is required.

A fresh macOS ARM64 consumer with no native override fetched the published toolchain and matched 22 assembly paths against the explicit managed fallback. Its execution log showed BuildLauncher and ArtifactTools. Both flag settings passed the 69 analysis targets. For a release check, use `python3 tests/graph_build/native_aot.py NEW_DIRECTORY PUBLISH_BIN osx-arm64 --released` with the extracted executables and SHA256SUMS in PUBLISH_BIN.

Run from the rules checkout after setup with a native linker, development libraries and Python. For Linux ARM64 the Ubuntu image added `clang` and `zlib1g-dev`. Use a fresh directory outside Git so a changing checkout revision cannot affect debug metadata.

```bash
bash scripts/check-native-tools.sh /tmp/new-aot-check
```

## Bazel test suites

The [contributor suites](../CONTRIBUTING.md#focused-bazel-tests) use a verified SDK and development-only dependencies. Bazel builds Tooling, ProjectSync, ArtifactTools and GraphBuild from declared sources. The C# project restores from a local feed of hash-verified NuGet archives. Each class runs in its own test action. Python fixtures copy declared inputs into `TEST_TMPDIR`. Analysis tests retain their synthetic SDK.

| Suite under `//tests/suites` | Coverage |
| --- | --- |
| `fast_unit_tests` | 46 cases from nine classes in `unit_tests`, selected for automatic CI |
| `unit_tests` | 174 xUnit cases in 15 C# classes. ProjectSync and shared graph controls (94), ArtifactTools (37), style and toolchain checks (13), shell and CI dispatch (26), launcher staging (4) |
| `graph_controls` | 29 direct graph fixtures |
| `portable_tooling` | 59 Python cases in 13 modules |
| `contributor_tests` | 173 Python cases covering source SDK (87), host tooling (65), bootstrap pins (9), benchmark helpers (7) and SDK contracts (5) |

The [manual integration suites](../CONTRIBUTING.md#integration-tests) use Bazel 9.3.3 and one SDK 11.0.100 test runner. The fixture selects its own SDK. All 13 targets in `//tests/integration:unix` passed in focused `bash scripts/bazel.sh test` runs on macOS ARM64. On Ubuntu 26.04 ARM64 the `complete_remote`, `traversal_remote`, `notargets_remote` and `sdk_remote` producers passed against a disposable loopback HTTP cache. These producer checks cover execution and evidence generation. Independent recovery requires the separate consumer run.

Before adding launcher staging, on a fresh Ubuntu 24.04 GitHub runner, `bash scripts/bazel.sh test //tests/suites:fast_unit_tests --test_output=errors` [passed all seven targets](https://github.com/keegan-caruso/msbuild-bazel/actions/runs/50063787781). The job took 64 seconds including setup. Individual targets took 0.8–3.7 seconds. This single run excludes slower classes and integration checks.

Sync uses one prepared-source path and a separate list for producer and package runfiles. On macOS ARM64 with Bazel 9.3.3, `bash scripts/bazel.sh test //tests/suites:managed_SyncInputs //tests/integration:quickstart //tests/integration:nuget_update` passed with the managed fallback. The SDK 11.0.100 input tests exercise path rejection and tree projection through `ProjectSync prepare`. A disposable quickstart also published and checked cached Sync with a generated directory input. On Windows Server 2025 x64, the cleaned-up native launcher published and checked both ordinary and cached Sync with Bash unavailable. The full Linux ARM64 cached Sync recovery suite was not rerun for this cleanup.

The Python suites exercise Python implementations, captured Starlark actions and system fixtures. Socket tests use loopback or temporary UNIX sockets. The partition test also runs the declared Python profile converter. The source SDK controls simulate producer inputs. Actual SDK builds, remote recovery and platform qualification have separate gates.

After option removal, `bash scripts/bazel.sh test //tests/... --jobs=2 --local_test_jobs=2` passed all 153 targets on macOS ARM64 with Bazel 9.3.3 and SDK 11.0.100. The 69 analysis targets and two SDK contracts ran first. The other 82 targets ran in the wildcard invocation. The profiling test checked DLL parity and phase timings with profiling off and on. Separately, `python3.14 -m unittest discover -s tests/sdk_repository -v` passed 30 repository tests, including both zstd cases.

A disposable quickstart loaded with `bazel query //:*`. The same query rejected obsolete positional Build and Sync calls, both Windows isolation settings, the former direct smoke attribute and a disabled Build cache attribute. See [migration](api.md#graph-caching). Native Windows was not requalified. The [prior ARM64 runs](https://github.com/keegan-caruso/msbuild-bazel/blob/79b7f0f10b7e3a38f6b4a64e7c7b06732c2795ff/docs/support.md#bazel-test-suites) covered the former 166-target suite.

## Application shortcut and sync diagnostics

At [18d24d28](https://github.com/keegan-caruso/msbuild-bazel/commit/18d24d288486515890988de1078771c22cea325b) on macOS ARM64, Bazel 9.3.3 and SDK 11.0.100, the following checks passed 54 common targets and 86 analysis and integration targets. The nested workspaces used a shared repository download cache. The source SDK fixture exercises declarations and preflight behavior. See [component qualification](#component-sdk-qualification) for actual Linux builds.

```bash
bash scripts/check.sh
bash scripts/validation.sh common
bash scripts/bazel.sh test //tests/analysis/... //tests/integration:init \
  //tests/integration:init_tests //tests/integration:quickstart //tests/integration:source_sdk \
  --test_timeout=900 --jobs=2 --local_test_jobs=1 --test_output=errors
```

On macOS ARM64 with Bazel 9.3.3 and downloaded SDK 11.0.100, `bash scripts/bazel.sh test //tests/integration:quickstart //tests/suites:managed_SyncContracts --jobs=2 --local_test_jobs=1 --nocache_test_results` passed the disposable quick start and 40 contract tests. The [shortcut](api.md#application-shortcut) ran the first sync, app, Publish layout, library layout and single and multiple executable tests. A reviewed `Library/*.cs` glob accepted new and removed files without regenerating the graph. An explicit addition outside that pattern failed `--check` with the added path. These checks cover package-free projects with a single framework.

### Workspace initialization

On macOS ARM64, Bazel 9.3.3 and SDK 11.0.100, `bash scripts/bazel.sh test //tests/integration:init` created declarations for an app, its referenced library and an executable test. It checked sync, ran the app and tests, and built an explicitly selected library. Negative cases rejected an existing BUILD file, existing graph, traversal, SDK mismatch and ambiguous entry points. [Initialization](api.md#initialize-an-existing-project) requires a registered SDK and trusted MSBuild inputs. The same C# fixture initialized a referenced library with centrally versioned Newtonsoft.Json 13.0.3, checked the generated graph with offline Restore, ran the app and passed its executable test. Init rejected a package graph without a root NuGet.Config. With `--mappings`, Init rejected a stale custom target digest before publishing locks. The reviewed file passed, including a package version change through `//:update`. See the [Dapper build](performance.md#dapper-with-reviewed-mappings). The package scenario has only run on macOS ARM64 with a public HTTPS feed.

On case-insensitive macOS ARM64, `bash scripts/bazel.sh test //tests/suites:managed_NuGetUpdate` preserved the authored `nuget.config` spelling in the lock when NuGet reported `NuGet.Config`. A change to the staged file during restore failed and left the original config and lock intact. Keep one root config. The duplicate-name control requires a case-sensitive volume. In a directory with three projects, Init kept the selected project’s lock and an authored sibling lock in the graph. It excluded the unused placeholder for the third project.

Fresh copies of [Dapper](performance.md#dapper-with-reviewed-mappings) and [Humanizer](performance.md#humanizer-with-a-reviewed-target) also passed the documented `init`, `bazel build //:app` and `bazel run //:sync -- --check` commands with their original lowercase configs, including Humanizer’s trusted signers. These runs kept the rules SDK pin and selected one framework per library. Dapper’s DLL still matched the locked CLI build.

The Init fixture ran [build comparisons](api.md#explain-an-incremental-build) on an initial build, a warm build with no spawns and an edit to `Library/Message.cs`. The graph action named the edited input. A synthetic cache hit checked reporting and argument omission. Replaying the earlier Linux app and edit logs also identified the library edit. This checks diagnostics only.

[Build profiles](api.md#profile-a-build) read the same execution log format. On macOS ARM64 the initializer test exercised a live edit, a saved hit with missing timing and command argument omission. Replaying saved Linux logs with ProjectSync on macOS ARM64 showed two executions after the source edit (graph 2.227 s, runtime layout 0.002 s) and ten hits among eleven recorded actions for recovery. These are sums of recorded action durations, independent of the wall clock and compiler counts.

The same initialization target exercised [multiple applications](api.md#multiple-applications) on macOS ARM64. It checked a shared library, both published layouts, a worker run, the aggregate test suite and an explicit .slnx subset. This covers project discovery and common Release settings.

On macOS ARM64 with SDK 11.0.100 and Bazel 9.3.3, `bash scripts/bazel.sh test //tests/integration:init_tests //tests/analysis/... --jobs=2 --local_test_jobs=1` passed 83 targets. A shared workspace discovered three VSTest projects with Microsoft.NET.Test.Sdk 17.14.1 and ran them with `--test_filter=Passes`. The fixture covered xUnit 2.9.3 with VS adapter 3.1.1, NUnit 4.3.2 with NUnit3TestAdapter 5.0.0 and MSTest 3.8.3. It ran xunit.v3.mtp-v2 4.0.0 with TrxReport 2.3.3 directly. These [test options](api.md#tests) were checked with the downloaded SDK and default dotnet host.

On the same host, the initializer fixture checked [workspace maintenance](api.md#refresh-a-workspace). The stale check preserved the edited graph, discovery added and removed an executable test, a hand-edited BUILD file stopped publication and changing a central package version refreshed the native locks and inventory. The new test and final Sync check passed.

On macOS ARM64 a disposable quickstart using exact `global.json` registration passed `bazel run //:upgrade -- --sdk 11.0.101` from SDK 11.0.100. The selected graph SDK and global pin matched, the application ran, the executable test passed and `bazel run //:update -- --check` reported no changes. The initializer fixture also rejected a malformed version and preserved the original declarations after a simulated Bazel failure. This [upgrade check](api.md#upgrade-an-exact-sdk-pin) covers the downloaded SDK only.

## Bazel-only graph validation

The retirement branch uses Bazel 9.3.3 and SDK 11.0.100 unless a fixture selects another SDK. Use fresh directories and run commands from the matching checkout. CI was not dispatched.

- **macOS ARM64** on the MacBook Pro. After the Release builds, source `scripts/env.sh` and run `python3 tests/graph_build/acceptance.py NEW_DIRECTORY`. All 16 slices and native quickstart passed, including Build, Pack, Publish, custom products, signing, MTP and VSTest. The repeat included the Restore fixes through `4e2765b3` and the package fallback in `a948d47c`. With two Bazel jobs and one local test, `//tests/analysis/...`, quickstart and nuget_hierarchy passed (83 total including cached tests). Linux-only cached_sync was skipped. The separate graph_layouts, source_globs, visual_basic and solutions integrations passed. At `169911e6` the solution test resolved the physical root for NuGet and matched all four DLLs against native MSBuild for both solution formats. The scaffold and analysis scripts passed, including execution requirements. With `RULES_MSBUILD_PYTHON` selecting Python 3.14, `bash scripts/check-dotnet.sh` built all four tools without warnings and verified formatting and passed 263 tests with four platform skips (one Windows path, two Linux package assembly, one non-POSIX rejection).

The following standalone probes also passed on macOS through `5e293c4b`. The consumer test counts six output-producing nodes and two coordinating nodes. It removes generated NuGet imports before checking a rejected version. Mixed-framework copies require explicit mappings when two producers would otherwise share a destination.

```sh
source scripts/env.sh
for probe in analyzers compiler_references configurations consumer_references entry_properties \
  external_projects initial_targets input_directories input_integrity invalidation managed_inputs \
  output_files packages prepared_restore profiling reference_roles replay resource_state \
  reviewed_dependencies temporary_outputs web; do
  python3.14 "tests/graph_build/$probe.py" || exit 1
done
```

- **Ubuntu 26.04.1 ARM64** in Apple Container (4 CPUs, 6 GiB). At `18e3f7e3` the quickstart producer executed one graph action and stopped. A fresh read-only consumer recovered it from the loopback HTTP cache, with six AC reads, 427 CAS reads and zero writes. Both phases executed the test. All 46 graph tree entries matched by path, content and mode. Run from the clean checkout after setup.

```sh
python3 tests/graph_build/linux_action_recovery.py "$evidence" \
  --rules "$PWD" --bazel "$PWD/scripts/bazel-launcher.sh" \
  --expected-revision "$(git rev-parse HEAD)"
```

The Ubuntu guest also passed `linux_sandbox.py`, `linux_paths.py` and `mappings.py` under `tests/graph_build`. Run `linux_prepared_restore.py --directory NEW_DIRECTORY` separately with no extra option, `--package` and `--generated`. At `701b7f36` the launcher restored package modes before read-only staging. At `c09107df` the POSIX launcher forwarded INT and TERM to its private process group and allowed up to two seconds for graceful shutdown. The Worker SDK cancellation check passed. At `c1f837b4` traversal Pack and Publish passed with prepared Restore validated against the synchronized contract. The package-copy mismatch and offline SDK controls also passed. See [stable Linux partitions](performance.md#stable-linux-partitions) for HTTP recovery.

Across the checkpoints, 21 Ubuntu ARM64 integration cases passed. At `4e2765b3` the Restore input test changed an ordinary producer without resyncing. Its bytes keyed Restore. Build-only inputs retained layout checks without keying Restore on content. Imports still require a fresh sync when changed.

Run these targets in bounded groups. For the last six at `be35b449`, the guest used a dedicated repository cache and a temporary 2 GiB loopback HTTP cache. The aggregate traffic includes uploads and does not establish independent recovery.

```sh
bash scripts/bazel.sh test --jobs=2 --local_test_jobs=1 --test_output=errors \
  //tests/integration:{il_sdk,worker_sdk,arcade_sdk,notargets,traversal,pack_publish_hooks} \
  //tests/integration:{source_globs,dynamic_sources,cached_sync,compiler_inputs,sdk_versions,nuget_sdks,package_copies} \
  //tests/integration:{restore_inputs,resolved_inputs}
RULES_MSBUILD_TEST_REPOSITORY_CACHE="$downloads" SDK_WEB_CACHE_URL="$url" RUNTIME_CACHE_URL="$url" \
  bash scripts/bazel.sh test --jobs=2 --local_test_jobs=1 --test_output=errors \
  //tests/integration:{runtime_locks,aspnet_runtimes,sdk_web,catalog_web,nuget_graph,resolved_package_copies}
```

- **Examples** at `18e3f7e3`, macOS ARM64. In separate copies of quickstart (11.0.100) and catalog-web (10.0.400) beside the rules checkout, run `bazel --batch run //:sync --jobs=2` and repeat with `-- --check`. Both generated files in each copy matched Git byte for byte.

### Source-runtime product on ARM64

On the Mac mini, Apple Container ran Ubuntu 26.04 ARM64 with four CPUs and 12 GiB. The setup at `edfdb39a` used runtime source `60629d14374c56f1cb51819049ad1fa529307f8d`. Package update, sync and both checks passed. The build completed all 46 actions. Reproduce on a fresh output path with the current checkout.

```sh
python3 scripts/setup-source-runtime.py "$output" --worker-memory-gib 12 \
  --image docker.io/library/rules-msbuild-source-runtime@sha256:610e05eac80fd22a8d36909d30d0ae7f6d5121ef3af78c5c2a8d0ec828309a9d
bash "$output/run.sh" --describe-runtime --verify-product
```

The measured run used two resumes. After a live Ubuntu package URL returned 404, the guest received 194 SHA-256-verified catalog files through Bazel's download directory, including 31 from the November 15, 2026 snapshot. The generated fallback in `a948d47c` independently recovered `uuid-dev` with a fresh repository cache. The initial product test appended an extra `workspace` directory. For the second resume, only the generated verifier changed to the exact bytes of `4b798ad0`. The producer outputs were retained. This run did not repeat setup from scratch on the final branch tip.

Both `//:app_test` and `//:runtime_test` passed. The verifier checked 172 managed assemblies and 16 native files against their producers, verified the archive bytes and executable modes, ran the app without an SDK using both the layout and extracted package, and rejected a missing CoreCLR (exit 135). The exported archive SHA-256 was `667664c057d300c8cf227a987b5879cb8df87e8737c1214fa0aa1a27bee5ba83`. This covers the unsigned IL developer product and selected APIs. Signing and the full upstream test suite remain outside this check.

## Source toolchains and NativeAOT

On macOS ARM64, `bazel run @dotnet//:doctor` for SDK 11.0.100 reported the host, runtime, disk space and a configured disk cache. The source SDK check rejected the unsupported host before building the VMR.

On macOS ARM64, `bash scripts/bazel.sh test //tests/integration:source_sdk //tests/suites:managed_SourceSdkArchiveTests` passed the doctor storage fixture with a stubbed output base and archive preparation tests. The managed bootstrap writer releases its temporary package file before expanding the VMR source. These tests check behavior and archive contents. They do not measure peak disk savings.

### .NET 11 VMR on Ubuntu ARM64

The [source SDK app](../examples/source-sdk-app/README.md) uses `dotnet.source_sdk` in a development checkout.

On native Ubuntu 26.04 ARM64 (4 CPUs, 11 GiB, Bazel 9.3.3), `bazel build @dotnet//:layout --jobs=2` built the installer tree directly from signed VMR 11.0.100 at `297acf93`. The rules verify the exact source files before changing the SDK packaging target, direct the upstream finish and leak checks to the installer tree, and record original modes and links before Bazel normalizes them. Both shared frameworks reported revision `297acf93` and version 11.0.0. These checks do not qualify distribution signing.

We compared the tree with the [archive from rules 770e5087](performance.md#source-sdk-cache-recovery). All 7,560 paths and modes and 332 link targets matched. Of 6,290 regular files, 6,260 matched byte for byte. The differences were 20 `.deps.json` files and 10 NuGet packages. The packages had identical entry names and order, 129 changed ZIP timestamps and 2,361 of 2,364 identical uncompressed files. The remaining three were also `.deps.json`. All 23 JSON documents matched except for package SHA-512 values. All binaries matched. This comparison covers independent builds and does not establish reproducible package hashes.

`bazel build @dotnet//:archive` then ran only the packaging action. After extraction, `diff -r` matched the original layout, and a sorted inventory from `find . -mindepth 1 -printf '%P\t%m\t%l\n'` matched the producer’s mode and link manifest exactly. `dotnet --info` ran from the extracted SDK.

The [consumer checks](performance.md#direct-source-sdk-build) passed before and after an app-only edit, including forced tests and sync. The [consumer scenarios](../tests/source_sdk/consumer_scenarios.py) exercised Pack, package consumption, Razor rendering and framework-dependent Publish using the recovered SDK. Two independent direct builds differed in the same 30 package and dependency files as the earlier archive comparison.

The [runtime-only app](../examples/source-runtime-11/README.md) ran and passed its forced smoke test using a recovered SDK action and a direct runtime projection. The app required no installer archive or product extraction. Only the explicit `@dotnet//:runtime_package` export created a runtime archive. After extraction, all 337 files and eight child directories matched the projected layout by path and mode, and all file contents matched. The exported host listed both 11.0.0 shared frameworks.

**Earlier archive-based handoff.** On Ubuntu 26.04.1 ARM64 (4 CPUs, 8 GiB, Bazel 9.3.3, two jobs), `bazel run //:app` assembled 214 pinned native packages, verified the signed VMR, bootstrapped SDK 11.0.100 and ran the three-project app in **30m30s**. The local SDK action took **29m25s**. This single run reused some downloads after an earlier analysis failure. No prebuilt product SDK, native archive or remote action cache was supplied. The full compiler layout includes FSharp, DotnetTools and NativeAOT packs. A separate [cross-host cache test](performance.md#source-sdk-cache-recovery) recovered the app on a second ARM64 guest. Workloads and signing remain unqualified.

With the same server, an unchanged run took **0.86s** and an implementation edit to Library/Message.cs took **2.66s**. Execution logs show only MSBuildGraph and MSBuildGraphRuntime reran for the edit. Forced tests passed before and after it, and `bazel run //:sync -- --check` passed.

The [optional host check](../msbuild/source_sdk/preflight.sh) probes prerequisites before the local build. On macOS ARM64, `bash msbuild/source_sdk/preflight.sh` rejected the unsupported host before starting Bazel. This check does not run Bubblewrap.

`bash scripts/bazel.sh test //tests/integration:source_sdk` passed on macOS ARM64. It checked repository generation, rejected incorrect versions, platforms and duplicate names and exercised launcher overrides and startup flags with a simulated Linux host. It also ran a local Bazel fixture that waited for the [progress launcher](../examples/source-sdk-app/README.md#what-bazel-builds) to report repository events before allowing the action to finish. Both component and final product scratch paths passed. A failing fixture kept the first NuGet error despite 150 later lines. These checks did not compile the VMR.

For Pack, Razor and Publish checks, run this from a disposable copy of the [example](../examples/source-sdk-app/README.md) after building the app. It generates a `scenarios/` package, reads `global.json`, reuses the app’s output base and shuts down that Bazel server. Use a fresh report directory.

```sh
python3 ../../tests/source_sdk/consumer_scenarios.py /tmp/sdk-consumer-report \
    --workspace . --output-base "$(bazel info output_base)" --require-source-reuse
```

On Ubuntu 26.04.1 ARM64, the preflight passed with a custom output base. With read-only remote caching enabled for both the app and the consumer commands, the app recovered SDK 11.0.100. Pack, package inspection and consumption, Razor rendering and Publish passed without recompiling the SDK. The published app ran on 11.0.0. Its executable and CoreLib paths matched the Publish graph’s execution SDK. Keep cache options consistent across commands using `--bazel-option` for the consumer script. Changing from remote top-level downloads to a local-only build can schedule a new SDK build.

The [.NET 11 runtime example](../examples/source-runtime-11/README.md) uses a downloaded 11.0.100 compiler. On the same Ubuntu ARM64 configuration, `bazel run //:app` and `bazel test //:smoke --nocache_test_results` loaded CoreLib and ASP.NET Core from the extracted 11.0.0 frameworks. `bazel build @dotnet//:runtime` exposed a 215 MiB tree with no installed SDK. A control with the wrong expected source revision failed during extraction.

With repository downloads prepared and the [source SDK archive cached](performance.md#source-sdk-cache-recovery), the app took 49.63 s of Bazel elapsed time in one run using two jobs, read-only remote caching and top-level downloads. This included downloading the archive, extracting the runtime (3.64 s) and compiling the app locally. An uncached producer builds the full distribution.

The following earlier measurements use the separate qualification recipe.

[ARM64 VMR recipe](../tests/source_sdk/LINUX_ARM64_11.md) builds SDK **11.0.100** and Core/ASP.NET **11.0.0** (`ubuntu.26.04-arm64`) from signed release VMR commit `297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f` using Clang 18.1.8 and [pin](../tests/source_sdk/pin-linux-arm64-11.json):
- Standalone Core runtime archive: **75,756,582 bytes**, SHA-256 `2600fd21410a9f04aa10b8130195b8e95dd87369efb1712578940edbb36c68d0` (ARM64 ELF host, hostfxr, CoreCLR, JIT).
- SDK archive: **411,487,487 bytes**, SHA-256 `993765849ca1f97d64ca1a157b34158b37dc75facff43d41707365dc8724ec85` (native binaries match standalone runtime byte-for-byte).

Producer Bazel smoke test built/ran a net11.0 app on 11.0.0; a separate ARM64 guest on the Mac mini ran the app DLL on both the SDK-derived and standalone Core runtimes. With producer stopped, a fresh guest recovered all 12 Bazel actions from read-only HTTP cache in **957 s** (matching SDK digest), ran body/API edits without rebuilding SDK, and passed NuGet Pack/consume, Razor, and Publish/run (runtime 11.0.0).

The pinned VMR11 C# layout omits `sdk/11.0.100/DotnetTools` and `FSharp` (214.55 MiB combined), plus the two NativeAOT packs. Extraction checks the seven pack directories and the immediate SDK version-directory inventory. The full compiler retains their original paths (`--extra_toolchains=//:produced_registered`). On Ubuntu 26.04 ARM64, the compact layout passed a Bazel graph build and forced smoke, NuGet Pack/consume, Razor rendering, and framework-dependent Publish/run. Earlier qualification exercised offline NativeAOT Publish/run with the full toolchain and Clang 18.

The source SDK smoke test selects the stripped runtime through `runtime_host`. On Linux ARM64, `PYTHONPATH=tests/source_sdk python3 -m unittest test_sdk_benchmark test_source_action_prepare test_source_action_recovery test_component_sdk11 test_runtime_strip` passed 37 tests. These fixture checks do not rebuild the VMR or measure remote recovery.

The [historical zstd probe](https://github.com/keegan-caruso/msbuild-bazel/blob/a623f952/tests/source_sdk/LINUX_ARM64_11.md#smaller-transfers) compressed a 411,487,487-byte SDK to 323,545,085 bytes (21.4% smaller). Both formats decoded to the same tar SHA-256. The [current module extension](api.md#migrating-archive-declarations) cannot import that archive.

The [unified SDK options](api.md#choose-the-sdk-and-application-runtime) passed the module integration fixture and Linux ARM64 action analysis from macOS. For both compiler choices, `bazel aquery 'deps(//:app)'` on the source SDK example with standalone mode showed one runtime layout, three native runtime actions and three standalone pack actions. Only the source compiler selected the three VMR actions. These checks cover selection. The end-to-end Linux measurements below used the explicit declarations.

#### Component cache checks

For private HTTP qualification on a single trusted test host, create an empty scratch directory and start the existing loopback service there. `--sdk` raises its limits to 18 GiB total and 4 GiB per PUT for large VMR inputs. The service rejects oversized uploads without eviction. It has no authentication and is for disposable test environments only.

```sh
work=$(mktemp -d)
python3 tests/graph_build/private_http_cache.py serve --sdk --socket "$work/cache.sock" --root "$work/data"
```

Follow the [component cache instructions](../examples/source-sdk-app/README.md#reuse-a-trusted-remote-cache) with `CACHE=http://127.0.0.1:18726`. Between producer and consumer write `recovery` to the service's `data/phase` file and wait for `data/metrics.json` to show that phase before allowing consumer access. It rejects writes in recovery mode. Stop the service after collecting request counts and compare the action logs.

On macOS ARM64, `python3.14 -m unittest discover -s tests/host_tooling -p test_cross_host_recovery.py` passed eight tests. A separate loopback probe got 404 for a missing blob, 400 for an invalid upload, 200 for a valid upload and 403 for a read-only upload. The blob remained readable. The component verifier accepted matching synthetic hits from recorded Linux action metadata and rejected an omitted compiler action, changed output size and local fallback. These controls check the protocol and verifier only.

#### Component SDK qualification

The [three-stage SDK](api.md#cache-sdk-components-separately) passed the same Ubuntu 26.04 ARM64 application, forced tests, library edit, sync check and optional archive export as the full VMR producer. The [consumer harness](../tests/source_sdk/consumer_scenarios.py) packed a library, restored and tested the package, changed the app output from 42 to 43, rendered Razor and executed the published app with the produced host and CoreLib. A separate checkout and fresh output base with the same disk cache passed `consumer_scenarios.py --require-source-reuse`. The harness requests the package explicitly for inspection even when its consuming graph is cached. The [measurements](performance.md#component-sdk-build) cover build stages and cross-host disk reuse.

Compared with the independent full VMR installer export, all 7,560 paths, modes and link targets matched. The 30 differing files were 20 `.deps.json` files and 10 NuGet packages. Package entry names and order matched. The differences were ZIP timestamps and package SHA-512 values in dependency metadata, including three embedded dependency files. All binary payloads matched. The full producer remains the default reference for release provenance and package comparisons. Neither workflow qualifies signing or byte-for-byte reproducible packages.

### F# and Visual Basic consumers

On Ubuntu 26.04 ARM64, Bazel 9.3.3 and the direct source SDK 11.0.100, both consumers recovered the same SDK action as the [C# app](performance.md#independent-sdk-recovery). Each sync log matched all 6,623 SDK output digests and sizes. A fresh output base then recovered both the SDK and app graph from the disk cache. Debian package assembly for link-preserving bundles runs locally because Bazel’s disk cache can omit empty directories referenced by symlinks. Prepared sync gives NuGet a writable scratch home.

- **Visual Basic** uses an explicit VB library and a C# app. A method-body edit changed `VB:1` to `VB:2`. The recovered app printed `VB:2`, and a second edit printed `VB:3`. Automatic compiler-reference qualification and Compile globs remain C# only.
- **F#** takes `FSharp.Core` from the SDK’s library packs and declares ordered `.fsi` and `.fs` inputs. An inline implementation edit changed 42 to 43. A forced test after recovery returned 43. Sync verification passed, and reversing the signature and implementation produced FS0238. The compact C# toolchain omits the F# compiler.

Use the [source SDK prerequisites](../examples/source-sdk-app/README.md#prerequisites). The commands require fresh directories. To require a previously seeded SDK action, append `--cache-url "$CACHE"` to each command.

```sh
python3 tests/source_sdk/visual_basic_consumer.py "$work/vb"
python3 tests/source_sdk/fsharp_consumer.py "$work/fs"
```

### Standalone CoreCLR with Bazel

Use the [Linux ARM64 app commands](../examples/source-runtime-app/README.md#linux-arm64-with-bazel) with Bazel 9.3.3, SDK 11.0.100 and `--jobs=1`. The qualification guest ran Ubuntu 26.04 ARM64 on Apple silicon with 4 CPUs and 12 GiB RAM. Bazel built the native products first, then the app and archive, forced both tests and ran the app directly. Disk and remote action caches were disabled. Retries reused local outputs, so these checks establish correctness only.

**10.0.0** at `60629d14374c56f1cb51819049ad1fa529307f8d` used the reviewed linker adjustment for CA1830, 121 pinned packages and 631 project configurations. The Bazel input audit matched 10,064 digests from the qualified workspace. The app loaded 172 framework assemblies. The archive check passed for those and 16 native binaries. All 648 files other than the changed provenance manifest matched the earlier setup archive in name, SHA-256 and mode.

**11.0.0** at `deae2e32bf0e018e09d64597b7c59b62b73bb3ce` used 137 packages and 702 project configurations. The [standalone .NET 11 app](../examples/standalone-runtime-11/README.md) requires `kind = "coreclr"`. Its contract includes 13 XLIFF translations and 9 API compatibility files beyond the original sync. All 10,716 source, lock and license files matched the qualified tree. The native build enables `FEATURE_DYNAMIC_CODE_COMPILED` as upstream `runtime.proj` does. Without it the archive check passed but the app crashed during JIT startup. After the fix both forced tests passed for 181 managed and 16 native binaries. Running the app from a freshly extracted runtime also passed with no SDK in that layout.

On macOS ARM64, `bash scripts/check-analysis.sh` passed 76 analysis tests and two SDK contract tests, including [product identity](api.md#product-identity) propagation and rejection of conflicting versions, platforms and provenance. These checks exercise declared metadata. The package test separately inspects executable modes and managed PE headers.

To check bootstrap independence, remove the compiler declaration, import and registration in a disposable copy of the [standalone module](../examples/standalone-runtime-11/MODULE.bazel). On Ubuntu 26.04 ARM64 (4 CPUs, 12 GiB), `bazel test @dotnet//:package_test --jobs=1 --nocache_test_results` verified 181 managed and 16 native binaries with only the producer SDK. Repeating the test with `@dotnet//:targeting_packs @dotnet//:runtime_packs @dotnet//:apphost_packs` also passed the managed PE checks. Both runs reused local actions. With an application source SDK registered, `bazel aquery 'deps(set(@dotnet//:runtime @dotnet//:native_products @dotnet//:package_test))'` still showed three native actions, one runtime layout and no VMR build. That mixed registration was checked at analysis only.

The [developer pack example](../examples/runtime-packs/README.md) passed `bazel test //:verify --jobs=1 --nocache_test_results` in a separate output base with a loopback action cache. Both C# publishes selected all 176 source-built reference assemblies and the Linux ARM64 apphost template. The framework-dependent app loaded CoreLib from the standalone runtime. All 196 self-contained runtime assets matched the declared runtime pack byte for byte and the app loaded its own CoreLib. In a separate empty-feed control, omitting the apphost pack failed restore with NU1101. This covers package-free console apps on the pinned 11.0.100 compiler. [Independent recovery](performance.md#standalone-runtime-pack-recovery) reused the managed and native builds on the same host.

The [component SDK example](../examples/runtime-packs/component/README.md) passed `bazel test @runtime_packs_app//:verify --jobs=1 --nocache_test_results --test_output=all` on the Mac mini Ubuntu ARM64 guest. Both publishes ran with the recovered VMR compiler and the standalone packs. The compiler digest matched the SDK product. The Linux and Ubuntu apphost templates matched the standalone apphost and differed from the VMR template. Both executables loaded CoreLib from the expected directory. The SDK build itself still needs the runtime packages produced by its own VMR graph.

The large external graph uses a Bazel parameter file to stay within Linux argument limits. Packaging dereferences the input tree staged by Bazel, and the test rejects archive links. Native x64 and remote-cache recovery evidence below applies to the earlier setup workflow.

### Standalone ASP.NET Core with Bazel

The [web example](../examples/standalone-aspnet-11/README.md) builds 101 projects from [dotnet/aspnetcore](https://github.com/dotnet/aspnetcore/tree/1def4cdc07dc10fc267136060e3ef5c1a96d4a99) and 31 from the same dotnet/runtime revision as CoreCLR. A generated SDK-style graph uses the source CoreCLR targeting pack and Arcade resource task. The reference pack checks all 132 assembly versions and public key tokens against the [inventory](../msbuild/source_runtime/11.0.0/aspnet/projects.json).

On Ubuntu 26.04 ARM64 with Bazel 9.3.3 and compiler SDK 11.0.100, `bazel test //:smoke --jobs=1 --nocache_test_results` passed from a fresh output base. The read-only same-host cache supplied eight hits, including CoreCLR managed Restore and Build. The native build driver changed after seeding, so all three native producers ran locally. The test checked both source receipts, loaded 132 web assemblies and received HTTP 200 from Kestrel. A subsequent `bazel run //:app --jobs=1` returned HTTP 200 with 36 local action-cache hits. `bazel aquery 'deps(//:smoke)'` showed one CoreCLR graph and one ASP.NET Core graph with no SDK distribution build.

Request the optional archive with `bazel build @dotnet//:runtime_package`. The standalone ASP.NET Core export matched all 824 regular files by path, SHA-256 and Unix mode. All 11 directory modes matched the read-only layout after removing sandbox write permissions during packaging. The extracted host listed both shared frameworks at 11.0.0.

This is a framework-dependent IL developer build. It omits ASP.NET Core analyzers, source generators and browser assets. The Windows-only EventLog assembly uses throwing stubs on Linux. The HTTP smoke test does not qualify those omitted workloads, self-contained web publishing or distribution parity.

## Remote build execution

The downloaded-SDK quickstart qualified ordinary graph and executable test actions over the Remote Execution API on Bazel **9.3.3** and SDK **11.0.100**. Separate Ubuntu 26.04.1 ARM64 client and executor guests used worker image digest `sha256:86d1c5d2ce11c9529a892fc428962f079a86cf968b2e1316cdea9106dee5f525`. The executor ran [NativeLink 1.9.0](https://github.com/TraceMachina/nativelink/releases/tag/v1.9.0) (Linux ARM64 archive SHA-256 `11142a64f0cc1a02a485e0e16dc22963f98505303eca4268488b384c296b9c64`) on a private guest network. It received the source, runner and SDK as Bazel action inputs. The worker had no client checkout mounted.

Run the [qualification driver](../tests/graph_build/remote_execution.py) on a Linux ARM64 or x64 client with a matching, digest-pinned REAPI worker. Omitting `--native-tools` explicitly selects the managed baseline. The x64 gate uses the native helpers shown below.

```sh
python3 tests/graph_build/remote_execution.py /tmp/new-rbe-results \
  --bazel "$PWD/.tools/bin/bazelisk" --executor "$RBE_ENDPOINT"
```

It compares a local sandboxed build and remote-only execution for a cold build, a library body edit and a public API edit. The cold remote run disables cache reads. Edited graphs allow cache reads, and each must have a new action digest and execute remotely. The test runs in every phase. For each pair, all 18 application, library, test and reference products matched by SHA-256 and Unix mode. Both edits changed the library implementation; only the API edit changed its reference assembly. Qualification covers the three-project quickstart. These comparisons cover ordinary quickstart builds. Publishing Native AOT applications and producing source-built SDKs or runtimes require separate remote-execution gates.

### Remote execution with native helpers

On Ubuntu ARM64 with the same Bazel, SDK and NativeLink pins, the [native helpers](api.md#native-aot-tools) published from `78355b75` and rules at `1f5f8980` passed the cold, body and API comparisons. The MacBook Pro ran separate Linux client and worker guests (image `sha256:64672468286099ac8808321b534a68406e6ebce5e3dffc24dcf02db771331bda`). The cold log recorded seven remote spawns including BuildLauncher for SDK runtime, bootstrap, graph and runtime copying, and ArtifactTools for layout. All 18 products matched local hashes and modes per phase.

Ubuntu 26.04.1 x64 passed the same cold, body and API checks on rules [`bc883e9d`](https://github.com/keegan-caruso/msbuild-bazel/tree/bc883e9d) with [native-v0.1.0](https://github.com/keegan-caruso/msbuild-bazel/releases/tag/native-v0.1.0) (Linux x64 SHA-256 `646f7a3364bb73dcea4b30d0fb58f25e2ab22914587c8d1aeed1d7718304ab4f`). The Bazel client and NativeLink 1.9.0 (x86_64 musl SHA-256 `8ddf5f4de8c4488e8507c9f7b760a03f67902dbafea7a5bbaaac720e29e0be0f`) ran under separate users on one VM over loopback. The executor could not read the client directory. The cold run had seven remote spawns and each phase matched all 18 local products by hash and mode.

Use a private executor with a fresh cache. Supply identical published Linux executables and the same rules revision on both clients. After the producer exits, transfer `seed.json` and make the frozen action cache and content store available over gRPC on the consumer host. Leave workspace outputs, Bazel state and repository caches behind.

```sh
# Producer
python3 tests/graph_build/remote_execution.py /tmp/new-seed \
  --bazel "$BAZEL" --executor "$RBE_ENDPOINT" --native-tools "$TOOLS"

# Independent Linux guest
python3 tests/graph_build/remote_execution.py /tmp/new-consumer \
  --bazel "$BAZEL" --executor "$CACHE_ENDPOINT" --native-tools "$TOOLS" --recover /evidence/seed.json
```

The Mac mini used a fresh Linux guest (image `sha256:86d1c5d2ce11c9529a892fc428962f079a86cf968b2e1316cdea9106dee5f525`) with the frozen NativeLink stores, cache uploads disabled and no executor configured. All five build spawns hit the remote cache. The executable test ran locally, the graph action digest matched the seed and all 18 downloaded products matched by SHA-256 and mode.

A second Ubuntu 26.04.1 x64 VM independently downloaded the same release and rules revision. After the executor stopped, only the seed receipt and frozen NativeLink stores crossed between VMs. With uploads disabled and no executor, all five build actions hit the remote cache, the test ran locally, the graph digest matched and all 18 products retained their hashes and modes. The driver rejects a shared boot ID. These checks establish separate guest boots, without verifying physical host placement.

### Windows x64 remote execution

The Windows Server 2025 x64 host above ran Bazel and a private Buildbarn worker on the **same VM over loopback**. The downloaded-SDK quickstart used the default native helpers and a missing `BAZEL_SH`. A cold build executed eight remote processes. A library body edit and a public API edit each executed four. All six local and remote tests passed. Each pair matched all 18 products by SHA-256 and mode, with distinct graph action digests and the expected reference assembly invalidation. This covers remote-only execution with local fallback disabled. Independent Windows hosts, remote MTP/VSTest and cache recovery remain unqualified.

Use the [Buildbarn bare configuration](https://github.com/buildbarn/bb-deployments/tree/8a81733e6fb3aaafcf2c14f2ef08dc2b141d9f70/bare) with bb-storage `20261215T161544Z-28351a6`, bb-remote-execution `20261216T200635Z-6fc22e7` and WinFsp `2.2.26323`. Select Windows, mount the worker at `B:`, bind services to loopback, use TCP port 8987 for the runner, set the gRPC message limit to 32 MiB and use two worker slots. Start with empty stores. Run from the checkout with the pinned Bazel version.

```powershell
$env:USE_BAZEL_VERSION = "9.3.3"
python tests/graph_build/remote_execution.py C:/new-rbe --bazel .tools/bin/bazelisk.exe --executor grpc://127.0.0.1:8980
```

## Shared cache on two Macs

The Apple Container wrapper defaults to pinned Ubuntu 26.04 ARM64 (`RULES_MSBUILD_CONTAINER_ARCH=amd64` for Rosetta). The SDK 11.0.100 and Bazel 9.3.3 pins are independent. The wrapper and prebuilt image install Bubblewrap 0.11.1-1ubuntu0.3 for isolated MSBuild comparisons and `libarchive-tools` 3.8.5-1ubuntu2.4 for extraction. GNU tar fails nested extraction under Rosetta on `openat2`/`ENOSYS` ([Ubuntu bug 2166326](https://bugs.launchpad.net/ubuntu/+source/tar/+bug/2166326)). Source archive creation still uses GNU tar. Outside the container, `RULES_MSBUILD_TAR` overrides `tar` after SDK archive hash verification.

Fresh Ubuntu 26.04 ARM64 and AMD64 Rosetta containers passed public downloaded-SDK quickstart (sandboxed Build, test, `RuntimeInformation.ProcessArchitecture` `Arm64`/`X64`, sync `--check`; does not qualify x64 source-runtime producer or Linux workers/recovery).

Share one HTTP(S) endpoint via host env (outside Git):

```sh
# Export a reachable endpoint as RULES_MSBUILD_SHARED_CACHE_URL first.
bash scripts/run-apple-container.sh bash scripts/bazel.sh test \
  //tests/integration:quickstart --test_output=errors
```

When set, the wrapper configures guest-only Bazel defaults: HTTP action cache, no disk cache, synchronous uploads, all downloads, 2 jobs, 1 local test (CLI flags override, `RULES_MSBUILD_CONTAINER_PREBUILT=1` forwarded for matching prebuilt images).

If guests cannot route directly to HTTPS, set `RULES_MSBUILD_SHARED_CACHE_SOCKET` to a running host UNIX socket forwarding raw bytes: wrapper mounts it and starts an opt-in Python 3 guest TCP relay mapping `/etc/hosts` to loopback (TLS verifies original DNS hostname without terminating TLS or URL credentials; lifetime follows disposable container).

Run one heavy container per host (default 4 CPUs / 6 GiB); check `df -h` (remote cache avoids duplicate action caches, not active outputs/SDK/package/repo space). Containers use `--rm`, keeping only `/evidence` and `artifacts/apple-container/run.*`. Recovery evidence still requires fresh bases and a stopped producer.

### Cross-host downloaded-SDK graph recovery

The [quickstart recovery fixture](../tests/graph_build/cross_host_recovery.py) checks that a fresh consumer recovers the producer’s Bazel actions and runs the tests. Set `RULES_MSBUILD_SHARED_CACHE_URL` in each guest. Use the same rules revision and nonce for both phases. See the [historical snapshot comparison](https://github.com/keegan-caruso/msbuild-bazel/blob/a7c86358984de8c60915fca651fb8a525895a0f3/docs/support.md#cross-host-downloaded-sdk-graph-recovery) for the retired third phase.

For repeat runs, the Apple Container wrapper accepts a host download directory in `RULES_MSBUILD_CONTAINER_ACQUISITION`; pass `--acquisition /acquisition` to reuse verified SDK downloads in the guest. Each host can prepare its own downloads.

Run inside the producer guest and save its report before stopping the guest:

```sh
python3 tests/graph_build/cross_host_recovery.py seed /qualification \
  --rules "$PWD" --revision "$REVISION" --nonce "$NONCE"
cp /qualification/report.json /evidence/seed.json
```

Transfer only `seed.json` to the consumer. Run the consumer in a fresh guest on the second host with the report at `/evidence/seed.json`:

```sh
python3 tests/graph_build/cross_host_recovery.py action /qualification \
  --rules "$PWD" --revision "$REVISION" --nonce "$NONCE" --seed /evidence/seed.json
```

## Instrumented test coverage

Native macOS ARM64, SDK **11.0.100** and Bazel **9.3.3** passed `python3 tests/graph_build/protocols.py --coverage` with real `coverlet.MTP` **10.1.1** and `coverlet.collector` **6.0.4**. The xUnit MTP and VSTest fixtures emitted instrumented LCOV into Bazel's combined report: the called dependency line had positive hits and an uncalled method had zero hits. Repeated runs used cached test coverage; three-shard collection merged correctly with each parameterized/ordinary case present exactly once. The original declared runtime assembly digest remained unchanged. Converter controls cover declared-source mapping, omitted ambient paths, malformed records, missing coverage for nonempty results and ordinary non-coverage execution. A skip-only run produced valid zero-hit coverage. See [coverage configuration](api.md) for declared package and source boundaries. Windows, Linux, F# and directory-source coverage remain unqualified.

## Test sharding

Native macOS ARM64 with SDK **11.0.100** and Bazel **9.3.3** passed `python3 tests/graph_build/protocols.py --sharding`: both real xUnit MTP and VSTest suites ran every discovered case exactly once across three shards, including parameterized cases and a skip. Filtered runs exercised empty partitions; failure propagation and repeated Bazel test-cache hits also passed. MTP UID selection uses location-independent display names for partitioning because framework UIDs can change with the private assembly path. See [test configuration](api.md) for prerequisites. Windows and Linux sharding remain unqualified.

## Windows qualification in progress

Windows x64 and ARM64 were tested at commit [21fc239](https://github.com/keegan-caruso/msbuild-bazel/commit/21fc239feec0b0cfc9dcd55486975f5c7c402c2e) with Bazel **9.3.3**, SDK **11.0.100** and runtime **11.0.0**. Each host built all four owned tools, then ran the unchanged 22 graph acceptance slices independently, continuing after a failed slice. No product overlays or launcher replacements were used.

| Gate | Windows Server 2025 x64 | Windows 11 Pro ARM64 |
| --- | --- | --- |
| Four prerequisite tool builds | Passed | Passed |
| Ordinary graph slices | **21/22 passed** | **21/22 passed** |
| Real MTP/VSTest protocols | **12/12 passed** | **12/12 passed** |
| Generated Bash launcher fixture | Passed, including strict cancellation and output collection | Passed with the same assertions |
| Upstream physical-runfiles quickstart | Passed | Passed |
| Default manifest-runfiles example | Sync check, expected app greeting, forced test and final sync check passed | The same four phases passed |

On both hosts, the only failing slice was the [former executable smoke probe](https://github.com/keegan-caruso/msbuild-bazel/blob/79b7f0f10b7e3a38f6b4a64e7c7b06732c2795ff/tests/graph_build/direct_executable_smoke.py) at the PE apostrophe boundary below. The subsequent standalone generated Bash fixture passed with its original assertions. Both source checkouts remained clean. **Full Windows graph acceptance remains unqualified** while that public executable boundary fails.

The x64 host was Windows Server 2025 build **26100**, with four CPUs / 16 GiB, Git Bash **2.56.1**, native Python **3.14.4** and Microsoft Visual C++ x64 Redistributable **14.52.37029.0**. The ARM64 host was Windows 11 Pro build **26300.9974**, Cobalt 100, with four CPUs / 16 GiB, native Python **3.13.9** and Git Bash **2.56.1** under x64 emulation; SDK, Python, Bazelisk and Clang executables were ARM64. Azure Run Command phases used a process-local Git environment and valid redirected stdin. Downloaded-SDK consumers explicitly selected `platforms = ["win-x64"]` or `["win-arm64"]` on `dotnet.sdk`; app, test and sync used default manifest runfiles. The upstream wrapper used `bazel --windows_enable_symlinks test --enable_runfiles //tests/integration:quickstart --nocache_test_results` and physical runfiles. Source-built Windows SDK producers and cross-host remote recovery remain unqualified.

Earlier full owned checks passed **158 tests / 37 platform-specific skips**, including builds and formatting of all four tools: x64 [770f89b plus the bounded discovery-pipe fixture](https://github.com/keegan-caruso/msbuild-bazel/blob/54d6eb5287ac24ee068a3b2b48febb56131ea760/docs/support.md#windows-qualification-in-progress), and ARM64 [dae0fcb](https://github.com/keegan-caruso/msbuild-bazel/blob/d24ad469b5ade7da8cc0f171aee524ff33f79d5a/docs/support.md#windows-qualification-in-progress). These are separately pinned owned checks, not reruns at this revision. The historical x64 **20/22** result and warm private-copy cache failure, its [stable-view repair and focused controls](https://github.com/keegan-caruso/msbuild-bazel/blob/dae0fcbaa0fba3aa8b601734512be6d4216ef720/docs/support.md#windows-qualification-in-progress), and the [source-group and direct-PID observer repairs](https://github.com/keegan-caruso/msbuild-bazel/blob/21fc239feec0b0cfc9dcd55486975f5c7c402c2e/docs/support.md#windows-qualification-in-progress) remain recorded at their revisions. The 21fc239 runs repeat their ordinary acceptance slices on one source pin.

For graph acceptance from Git Bash, set `RULES_MSBUILD_PYTHON` to native Python, `RULES_MSBUILD_DOTNET_ROOT` to the verified SDK directory matching the host architecture and `CC` to a native C compiler that accepts `-o`. The native generator fixture compiles its own Windows executable and stages its companion data.

The upstream Bazel integration test runner opens its inputs in a physical runfiles tree. To run that wrapper directly on Windows, use `bazel --windows_enable_symlinks test //tests/integration:quickstart --enable_runfiles` from an account allowed to create symlinks. The example app, test and sync targets also support default manifest runfiles.

On Windows ARM64, ProjectSync staged a read-only producer and completed the tree membership and digest replay control while preserving the producer file. Run `bash scripts/test-managed.sh -method SyncInputs.TreeContractGuardsMembershipAndHashesBytes` after building ProjectSync and GraphBuild.

ProjectSync preserves short declared Windows SDK paths. For deeper roots, it uses an owned temporary directory link when that gives MSBuild a shorter path; disposal removes the link without traversing the SDK. This avoids Win32 import-condition failures in deep Bazel repository caches. With SDK 11.0.100 on native ARM64, the package-SDK fixture passed, and the deep-SDK compiler-qualification control verified complete references, source attributes, two critical SDK file digests and link cleanup. These controls require Windows symlink permission.

Ordinary Windows graph actions use owned shorter workspace and SDK directory views when that reduces their paths. The views point to the original declared trees; the runner restores its previous working directory before removing the links without traversing their targets. This avoids MSBuild Copy treating long private package paths as missing. A native x64 control reproduced MSB3030 for a real 269-character input and copied identical bytes through a shorter view. With SDK 11.0.100, the combined graph-view and private protocol-staging controls passed all 12 real MTP/VSTest cases, including dependency-body invalidation, on native x64 with Bazel 9.3.2 and 9.3.3 and on native ARM64 with Bazel 9.3.2.

Ordinary Windows ProjectSync compiler qualification uses disposable MSBuild worker processes so loaded task assemblies are released before its private package tree is deleted. On native x64 with SDK 11.0.100, the [real-task regression](../tests/managed/SyncContracts.cs) reproduced the in-process DLL cleanup failure and passed with worker processes, preserving the source DLL and removing the private workspace.

For external targets such as `bazel run @rules_msbuild//:init`, the native Windows launcher also receives a main-workspace alias for its request file. With Bazel 9.3.3 and manifest runfiles, this prevents an empty `_main/.runfile` entry. The [Windows x64 probe](https://github.com/keegan-caruso/msbuild-bazel/actions/runs/50566833656) reached WinForms restore after this change. That run stopped on Visual Studio's machine-wide NuGet configuration. ProjectSync now points both Program Files variables at private directories during lock generation. The Windows case in `bash scripts/bazel.sh test //tests/suites:managed_NuGetUpdate` plants a malformed machine config and requires restore to succeed with the workspace config.

Package Init preserves the selected SDK path across restore and graph evaluation. Previously, [Windows x64 Init](https://github.com/keegan-caruso/msbuild-bazel/actions/runs/50567268498) resolved the short SDK path during restore and then rejected `Sdk.props` from the physical directory as an external input. The managed NuGetUpdate suite exercises Init with a linked SDK and a local package feed.

The Windows fallback without matching [native tools](api.md#native-aot-tools) uses the pinned shell toolchain's native executable launcher and declared runfiles library. Bash and managed consumers accept manifest or directory runfiles; native .NET arguments are explicit Windows paths. Graph actions keep profile, AppData, temp, and NuGet machine-settings paths under scratch. An empty private `PROGRAMFILES` base avoids NuGet's `RestoreTask` failing with null `path1`. ProjectSync emits LF JSON so generated-file checks agree across hosts.

Windows executable-test output directories use private writable folders and copy their files out on exit; Git Bash can copy directories when asked to create a symlink. The standalone generated Bash fixture covers spaced nested outputs, copy-error cleanup, literal argv/stdin, owned native host/descendant cancellation with an unrelated sibling left alive, and directory/manifest lookup. This is separate from invoking the public PE launcher with literal quoted arguments. POSIX PTY, executable-mode and newline-filename controls are explicitly unrun on Windows.

**Windows Bash fallback argument limitation.** On native x64 and ARM64, a Bazel-generated `.exe` can fail before the application starts when an argument contains an apostrophe. Bazel 9.3.2’s [Windows Bash launcher](https://github.com/bazelbuild/bazel/blob/9.3.2/src/tools/launcher/bash_launcher.cc#L60-L74) joins the script path and arguments into a single `bash -c` command. Its [escaping helper](https://github.com/bazelbuild/bazel/blob/9.3.2/src/tools/launcher/util/launcher_util.cc#L148) leaves the apostrophe unescaped, so Bash reads it as an opening quote. The [current smoke test](../tests/graph_build/executable_smoke.py) retains the literal argument containing both quote characters that triggered this error. The generated script and .NET application never receive the arguments. [Bazel 9.3.3](https://github.com/bazelbuild/bazel/compare/9.3.2...9.3.3) uses the same launcher code. Full Windows graph acceptance remains unqualified.

Contract keys use `/`; native paths handle filesystem IO. Device names, alternate streams, invalid filename characters, trailing dots/spaces, and case/separator ownership aliases have controls. Windows 8.3 aliases and hardlinks remain outside these lexical checks. Run `python3 tests/graph_build/input_integrity.py` and `python3 tests/graph_build/output_ownership.py` after building GraphBuild for the portable source controls.

Native Windows Build and Sync use the caller's permissions. The [historical Windows isolation qualification](https://github.com/keegan-caruso/msbuild-bazel/blob/79b7f0f10b7e3a38f6b4a64e7c7b06732c2795ff/docs/support.md#windows-graph-filesystem-isolation) applies only to the retired implementation.

## Qualified SDKs

Qualified on Linux ARM64 (Bazel 8.8.0 / 9.2.0): public sync, raw MSBuild parity, edits, failures, cached/uncached workers:

| SDK / project | Qualified behavior | Native suite (`//tests/integration:`) |
| --- | --- | --- |
| .NET | Managed graphs, Build/Publish, app/test layouts | `quickstart` |
| Traversal 4.1.82 | Nested coordinators, conditional/wildcard references, multi-target children, Pack/Publish | `traversal` |
| NoTargets 3.7.0 | `.proj`/`.csproj` file producers, nested Traversal, explicit products and downstream invalidation | `notargets` |
| Worker + Hosting 10.0.11 | Worker template, Build/Publish and bounded execution | `worker_sdk` |
| IL 10.0.0-rtm.25509.106 | `.ilproj`, managed consumers, deterministic DLL/PDB, Build/Publish | `il_sdk` |
| Arcade 10.0.0-beta.25509.106 | SDK composition, versioning, Build/Pack/Publish and generated packages | `arcade_sdk` |

Avalonia Desktop **12.2.0** passed on native macOS ARM64 with SDK **11.0.100** and Bazel **9.3.3**. Public sync declared the Avalonia XAML items and 24 locked NuGet archives. The graph binary opened an AppKit window, loaded its compiled XAML and delivered two programmatically raised button clicks to C#. Changing only the button text rebuilt the assembly and the next window displayed the edited value. From a graphical login session, run `python3 tests/graph_build/avalonia.py /tmp/fresh-avalonia`.

Web/Razor [graph controls](../tests/graph_build/web.py) cover compile/replay, Razor edits, and assembly attributes. `//tests/integration:sdk_web` passes cold on Ubuntu 26.04 ARM64 (SDK **11.0.100**, Bazel **9.3.2**, bundled ASP.NET without `runtime_host`; Build/test/Publish, compiled Razor + static assets; exact hashes + metadata except validated SDK `Last-Modified` timestamps; same cold check passes catalog with SDK **10.0.400**; 4-CPU / 6-GiB control, not general Blazor/Publish). Historical SDK **10.0.400** (8.8.0 / 9.3.0) also qualifies byte-exact HTTP action + forced project recovery (3 hits / 0 compilations, including timestamps).

Historical pre-retirement Blazor Server qualification passed on native macOS ARM64 / SDK **11.0.100**. A Razor component rendered over HTTP, and an explicit SignalR `StartCircuit` invocation reached `CircuitHandler.OnCircuitOpenedAsync`; that run exercised the retired graph plugin (1 hit on repeat, 1 miss after a Razor edit). The current fixture `python3 tests/graph_build/blazor.py` runs fresh `GraphBuild action` builds without a project cache and checks byte-identical rebuilds and Razor edit invalidation (run with `RULES_MSBUILD_DOTNET_ROOT` pointing to the pinned SDK after building ProjectSync and GraphBuild in Release; post-retirement rerun not separately recorded here). The fixture acquires the pinned static-assets package before offline Restore. Browser events, reconnect, WebAssembly, and Publish remain outside this control.

Blazor WebAssembly passed on native macOS ARM64 / SDK **11.0.100** / Bazel **9.3.3**, using `Microsoft.NET.Sdk.BlazorWebAssembly` and 26 hash-locked official NuGet archives (including the **11.0.0** browser runtime). Public sync/check and sandboxed graph Build restored offline from the declared inventory. Headless Chrome **158.0.8127.38** executed the managed app, reported `ProcessArchitecture.Wasm`, and two mouse clicks advanced the Razor C# counter from 0 to 2. A Razor edit changed the managed DLL and rendered revision; the edited app passed the same browser check. Reproduce with Node **22+**, Chromium, and the pinned Bazelisk bootstrap:

```sh
python3 tests/graph_build/blazor_wasm.py /tmp/fresh-wasm-qualification \
  --browser /path/to/chromium
```

The fixture stages the SDK Build static-assets manifest from the graph workspace into a temporary static-only HTTP site. It downloads verified SDK/package archives; no installed WASM workload or host SDK is used. Scope is the interpreter-based standalone Build and managed browser events; Publish, trimming, AOT/native relinking, hot reload, service workers, source-built browser runtimes, other browsers/platforms and cache recovery remain unqualified.

[Package-backed catalog](../examples/catalog-web/README.md) (5 projects: Newtonsoft.Json, Humanizer, embedded data, Razor, static assets): `SDK_WEB_CACHE_URL=http://cache:8080 bash scripts/bazel.sh test //tests/integration:catalog_web --test_output=errors` passed 8.8.0 / 9.3.0 on Linux ARM64 (Publish parity, body 4 hits / 1 compile keeping ref bytes, API 1 hit / 4 compiles, remote Restore/graph hits, forced 5-hit / 0-compile HTTP recovery; eval reuse off since Razor API changes can reevaluate).

On Ubuntu 26.04 ARM64, Bazel 9.3.3 passed `//tests/integration:sdk_locks` and `//tests/integration:runtime_locks` using verified release metadata. Controls include missing metadata after locking, stale versions, incorrect hashes, damaged archives and a mismatched SDK runtime directory. The SDK control uses 10.0.302. Three Windows ZIP selection and layout checks and eight runtime repository tests passed on macOS ARM64. The Windows executables in these tests are inert.

Historical `//tests/integration:sdk_versions` passed **8.0.425**, **9.0.318**, and **11.0.100-rc.1.26425.128** (predates stable-only adapter requirement; active matrix uses **10.0.302** and **11.0.100**; see [adapter requirements](api.md#sdks)). Historical `//tests/integration:sdk_policies` passed both pins on Linux ARM64 (patch/feature/prerelease selection, locked reuse, migration, refresh; `9.0.300` / `latestPatch` → **9.0.318**; `@dotnet//:update` + `--nuget-update`; active consumer requests `10.0.300` / `latestPatch` → **10.0.302**; all 24 repo controls passed on macOS ARM64 / 9.3; other roll-forward policies unsupported; uses published releases).

`//tests/integration:source_globs` passed both pins on macOS/Linux ARM64 (local/external-module compilation, body edits, pinned membership, undeclared cross-repo rejection).

### Windows desktop

Native Windows Server 2025 x64 (build **26100**), SDK **11.0.100** / desktop runtime **11.0.0** and Bazel **9.3.3** passed the [WPF/WinForms fixture](../tests/fixtures/windows-desktop/README.md) against [0585bf8](https://github.com/keegan-caruso/msbuild-bazel/commit/0585bf8f8b67433febcf02774a7fc61e3755326e) plus the test-only fixture. Three standard SDK projects use `UseWPF`, `UseWindowsForms` and a shared C# library. The declared Windows SDK archive supplies the WindowsDesktop SDK, reference pack and runtime; no desktop workload installation or host-path SDK repository is used.

Public sync/check, generated `app_graph` Build and both `msbuild_graph_binary` launchers passed. WPF loaded compiled XAML and invoked its bound button event twice on an STA thread. WinForms created a form handle, processed messages and invoked its button event twice on an STA thread. After editing the shared C# library and WPF XAML, both apps produced the new expected output, BAML and library hashes changed, and sync `--check` passed. Execution logs confirmed both graph builds ran locally without a cache hit, with remote/disk caches disabled. Reproduce with the pinned native Bazelisk, Python and Git Bash prerequisites:

```powershell
& $env:RULES_MSBUILD_PYTHON tests/graph_build/windows_desktop.py C:\fresh-desktop-results
```

The Windows Server 2025 x64 rerun with SDK 11.0.100 and Bazel 9.3.3 passed both versions after the driver requested retained intermediates and read BAML there. The earlier workspace-only lookup failed after both apps ran. This check uses the downloaded framework.

WPF `Page` inputs use the existing explicit sync item mapping shown in the fixture. This qualifies control creation, compiled XAML and event behavior under the caller's Windows desktop. Interactive rendering/input, designers, deployment/Publish, and ARM64 desktop execution remain unqualified. The public PE argument limitation described above is unchanged.

#### Building desktop libraries from source

The [pinned source probes](../tests/graph_build/upstream/desktop11.md)
cover System.Windows.Forms, WindowsBase and PresentationBuildTasks on macOS
ARM64. See [managed DLL comparisons](performance.md#managed-desktop-projects).
On case-insensitive APFS the original System.Xaml props spelling and
MSBuild's import spelling initially collided in Bazel. With both Sync and
GraphBuild using the authored name, the WindowsBase RC SDK probe passed
Build and Sync without renaming the file. All 16 layout hashes matched the
renamed control and the repeat recorded zero spawns.

On macOS ARM64, `bazel run @rules_msbuild//:init -- --solution Winforms.sln --mappings mappings.json`
with the upstream RC SDK identified three unsupported entries (Accessibility.ilproj,
BuildAssist.msbuildproj and Microsoft.Private.Windows.Polyfills.shproj).
The same command for Microsoft.Dotnet.Wpf.sln identified 32 .vcxproj entries.
Both stopped before compilation. Accessibility works as a dependency of the
managed WinForms graph.

The manual [upstream solution controls](../tests/graph_build/upstream/desktop11.md)
passed on GitHub image `win25-vs2026` version `20261213.340.1`, MSBuild
18.13.1.56102, CMake 4.3.1-msvc1 and SDK 11.0.100-rc.1.26425.128. Both
Windows 2022 attempts failed SDK resolution with MSBuild 17.14. The new
image passed despite missing legacy component IDs including SDK 19041.

| Release x64 solution | Job time | Build command | Warnings | DLL and EXE paths hashed |
| --- | ---: | ---: | ---: | ---: |
| [WinForms](https://github.com/keegan-caruso/msbuild-bazel/actions/runs/50550157264) | 4m 39s | 244s | 12 | 5,375 |
| [WPF](https://github.com/keegan-caruso/msbuild-bazel/actions/runs/50550024587) | 8m 15s | 423s | 0 | 1,784 |

Counts include test outputs and repeated copies. WinForms reported NuGet
audit warnings in upstream test dependencies. WPF produced PresentationFramework,
DirectWriteForwarder and wpfgfx_cor3. These jobs ran upstream build.cmd.

A [separate manual run](https://github.com/keegan-caruso/msbuild-bazel/actions/runs/50565416811)
enabled `tests` with the same source pins. Each x64 test process loaded
the corresponding product from its test directory and its SHA-256 matched
the source-built Release DLL.

| Upstream suite | Passed | Skipped | Failed |
| --- | ---: | ---: | ---: |
| System.Windows.Forms.Primitives | 1,323 | 22 | 0 |
| System.Xaml | 2,394 | 0 | 0 |
| WindowsBase | 21,014 | 2 | 0 |

These are representative unit suites. The pinned WPF tree disables the
local DrtXaml hook. A separate macOS SDK 11.0.100 restore probe found
an unversioned System.Reflection.Emit dependency (NU1015). Supplying 4.7.0
in a disposable copy exposed .NET 6 test projects referencing .NET 11
products (NU1201). DrtXaml did not run.

The [Windows Bazel comparison](https://github.com/keegan-caruso/msbuild-bazel/actions/runs/50591979126)
ran `//tests/desktop:winforms` and `//tests/desktop:wpf` through the manual
workflow with `graph=true` and `tests=true`.
On the same image and SDK, each fresh managed graph passed Init, Build
and Sync `--check`. Each local repeat recorded zero spawns. See the
[graph selections and exclusions](../tests/graph_build/upstream/desktop11.md#windows-bazel-graphs)
for .NET Framework and API validation limits.

| Bazel graph | Projects | NuGet archives | DLL paths | Identical SHA-256 |
| --- | ---: | ---: | ---: | ---: |
| WinForms with Drawing and Visual Basic facades | 12 | 51 | 252 | 195 |
| WindowsBase | 6 | 24 | 32 | 26 |
| PresentationBuildTasks | 1 | 9 | 14 | 13 |

Every DLL path had a control, counting repeated copies. Only the 234
resource DLLs matched by hash. All 64 other DLL paths differed. Each
suite above ran again with its Bazel-built DLL in a copy of the upstream
test directory. The startup hook verified the loaded file and hash.
All three matched the control totals, with other dependencies still
supplied by the control.

On both Windows and macOS, PresentationCore and PresentationFramework
stop at DirectWriteForwarder during graph loading. Native Bazel builds,
reference packs and a complete source-built desktop runtime remain open.

### Graph editor snapshots

User setup and export procedure: [graph-editor snapshot workflow](../examples/graph-editor/README.md) (report contract: [`DesignTimeBuild`](api.md#build-and-artifacts)).

- **Design-time Compile control:** On macOS ARM64 / SDK **11.0.100**, three linked projects (including incomplete C# source) passed `DesignTimeBuild`: the consumer resolved framework references and staged sources from `report.json`, matched project references to configured outputs, and observed edited symbols and source membership without compiling a DLL. After a Release build of GraphBuild, run `python3 tests/graph_build/design_time.py --bazel` with `RULES_MSBUILD_DOTNET_ROOT` set.
- **Classic-solution interactive Zed run:** On native macOS ARM64 / Bazel **9.3.3** / SDK **11.0.100**, Zed **1.28.1** with C# extension **1.3.0** and unmodified **csharp-ls 0.29.0** (Roslyn **5.12.0**) loaded three graph-linked projects using the classic `graph.sln` format. Normal hover returned `int answer` and Go to Definition navigated across the project edge to the active declaration. Changing only a graph preprocessor symbol, resyncing, and exporting a fresh snapshot changed hover to `string answer` and selected the other declaration with identical authored C# bytes. An unsaved editor rename produced `string editedAnswer` while the copied disk file stayed unchanged. No graph project DLL was compiled.
- **SLNX validation and server-load evidence:** The exporter now writes `graph.slnx`. On SDK **11.0.100**, MSBuild validated `graph.slnx` with all three projects selected for `Release|AnyCPU`, and `csharp-ls` loaded both the cold and edited SLNX snapshots. The static project descriptors matched the observed classic-solution editor session after staging-root normalization. A separate real-server canary load passed for both snapshots with a copied `Directory.Build.props` importing a nonexistent file, proving the static descriptors avoid authored project evaluation; that canary check is separate from the observed interactive GUI session.

To prepare cold and edited snapshots for the same three-project producer (after building ProjectSync and GraphBuild in Release with explicit SDK/Bazel tool overrides):

```sh
python3 tests/graph_build/ide_client.py /tmp/fresh-ide-qualification
python3 tests/graph_build/ide_client.py /tmp/fresh-ide-qualification --edited
```

Configure and open each snapshot using the [graph-editor snapshot workflow](../examples/graph-editor/README.md). Add `--rpc-log /path/to/log` to `configure_zed.py` to retain the server's official wire log. The receipt checker reads captured client traffic (sending no LSP requests) and checks hover, cross-project definition, unsaved edits, and the unmodified server archive against [client-pin.json](../examples/graph-editor/client-pin.json). These interactive checks are opt-in and outside unattended acceptance. Exporter unit controls run with:

```sh
python3 -m unittest discover -s tests/tooling -p test_graph_editor.py
```

Limits: snapshot copies are independent and refresh is explicit (no automatic refresh or writeback). Qualification covers these semantic operations, not arbitrary editor features, analyzers, designers, refactoring, Windows launchers, or other client/server versions.

### Local Debug watch and hot reload

User configuration and handoff procedure: [local Debug source paths and watch](api.md#local-debug-source-paths-and-watch).

Watch and managed hot reload passed on native macOS ARM64 / SDK **11.0.100** / Bazel **9.3.3** with a graph-built Debug console app and project-reference library. The declared SDK's watch agent applied an edited library method while the process retained its PID and instance identity and its counter continued increasing; all six staged/graph DLL and PDB hashes stayed identical and the graph callback did not run. `Ctrl+R` then rebuilt through the graph, changed disk artifacts, and started a new PID with reset state. A separate `--no-hot-reload` run automatically rebuilt and restarted on a source edit, reporting the new method result from changed disk products. Ordinary portable PDB paths did not produce a delta; the opt-in `debug_source_root` local Debug source mapping supplied matching document paths. That pre-retirement run verified local project-cache misses across mappings; the current `tests/graph_build/watch.py` fixture checks that different `debug_source_root` mappings produce distinct Bazel action products, and rejects invalid roots and unsupported execution modes.

Limits: qualifies a C# method-body edit, explicit restart and automatic restart-on-edit on macOS ARM64, not general rude edits, Razor/UI hot reload, IDE debugger integration, other hosts, or coverage with local PDB paths.

## Cache diagnosis

Record exact rules commit, SDK/Bazel versions, platform, and command. Keep the first failure before retrying; use a fresh disposable output base for recovery checks; track SDK acquisition separately from Bazel action hits.

| Symptom | Evidence to inspect | Next check |
| --- | --- | --- |
| Unchanged Bazel action runs again | Execution log `mnemonic`, `runner`, `cacheHit`; changed command/action env | Compare declared inputs, flags, and SDK/rules pins (a cache endpoint flag change alters the experiment). |
| Graph recompiles after an edit | Compare `MSBuildGraph` execution logs and profiled `compilerTasks` | Check partition boundaries, direct inputs, compiler references and runtime copies. |
| Restore runs after a source edit | Inspect `MSBuildGraphRestore` inputs and `preparedRestore` | Check membership, package locks, project definitions and the declared Restore contract. |
| TLS handshake/body timeout | First client error and cache/relay connection counts | Confirm guest TLS trust and reachability, then bound concurrent connections. Keep verification enabled. |

For graph diagnostics, set `profile_build = True` and build the graph with `--output_groups=+diagnostics --execution_log_json_file=PATH`. Keep `bazel-bin/NAME.graph/report.json`, the sibling binlog and the execution log. The report includes operation totals and phase timings. Remove `RULES_MSBUILD_GRAPH_EVALUATION_PROFILE` from scripts and stop reading `evaluationProfile` from reports. The per-import logger is retired. Profiling adds work and some phases overlap. Remote counters cover successful logical payloads only. An unchanged cache size or read-only mode alone cannot establish zero network PUTs. For sync diagnostics, set both the launcher and action environment variables below.

```sh
RULES_MSBUILD_SYNC_PROFILE=1 bazel run //:sync \
  --action_env=RULES_MSBUILD_SYNC_PROFILE=1
```

Retain `PROJECT_SYNC_PROFILE` phase records from the log (launcher reads process env; cached preparation reads `--action_env`). Keep logs and binlogs outside Git.

## Dependency updates and security triage

Maintainers own bootstrap pins, package catalogs, and optional benchmark deps: verify upstream advisory/fix, call sites, and fresh-env validation before updating; keep source-product, bootstrap, and historical measurement pins separate.

Optional benchmark env pins GitPython **3.2.1** (replacing 3.1.62, which had 7 GitHub alerts: 5 high, 2 moderate; used by pinned bazel-bench for clone/fetch/checkout). Fresh `scripts/setup-bench.sh` passed dep checks, real clone/fetch/checkout controls, and 4 owned measurement tests (does not audit arbitrary repos or guarantee zero future alerts). For release candidates, review alerts and [work queue](../WORK_QUEUE.md), run behavioral/scaffold/style gates, preserve pins/reports/limits, and publish via reviewed change.

## Limits

- Linux stable paths require Bubblewrap and nested namespaces.
- Unknown SDKs/workloads and whole-repo runtime/native parity are unqualified.
- Custom task/analyzer/generator reads, package side effects, and output ownership require contracts; Build compiler selections do not qualify Pack/Publish.
- Build trusted projects. Sandboxing and graph isolation provide different guarantees. Tree exports reject project-authored links. Bazel may create symlinks for exact split file exports.
- HTTP publication lacks atomic divergent-writer guarantees. Executable-test sharding remains unsupported.

Run suites: `bash scripts/bazel.sh test //tests/integration:SUITE --test_output=errors` (fresh dirs, separate containers for recovery, reports outside Git). See [Contributing](../CONTRIBUTING.md) and the [versioned record](https://github.com/keegan-caruso/msbuild-bazel/blob/fa2764b55f630ae0462e836aa3163b0807f07f7f/docs/support.md).

## Historical qualification

**Retirement branch status:** the qualification evidence below is historical. Project snapshot, qualification-cache and Build-seed commands require the [pre-retirement rules revision](https://github.com/keegan-caruso/msbuild-bazel/tree/a7c86358984de8c60915fca651fb8a525895a0f3) or the specific earlier revision recorded with the measurement. They do not qualify the new Bazel-only cache implementation. See the work queue for review status and the API for current usage.

Each uncached graph action starts a fresh MSBuild process. Previous platform-worker qualifications and commands apply to revision `e51c0e0`. See [graph caching](api.md#graph-caching) for migration. The [previous qualification record](https://github.com/keegan-caruso/msbuild-bazel/blob/6cb6a95/docs/support.md) covers the retired platform workers.

MSBuild graph execution is the sole backend. Current baseline: SDK **11.0.100**, Bazel **9.3.3** only (Bazel 8.x dropped). Adapter compilation requires MSBuild 18+ (SDK 10+; SDK 8/9 unsupported; repository resolution controls may still use synthetic older names without compiling adapters).

`USE_BAZEL_VERSION` overrides `.bazelversion`; source-runtime setup records it and rejects resume with a different version. Native macOS ARM64 passed all 54 Bazel analysis tests and the execution-requirements checks on 9.3.3. Historical measurements below retain the Bazel version used for each run; release gates are tracked in [the work queue](../WORK_QUEUE.md). See [release distribution and rollback](api.md#pin-update-and-roll-back-the-rules).

Inputs, packages, tool layouts, generated files, and output ownership must be explicit (sync does not trace arbitrary task reads or acquire missing packages).

Native macOS ARM64 (SDK **11.0.100**, Bazel **9.3.2**) passes `scripts/check.sh`, analysis/execution-requirements/version controls, and `scripts/check-dotnet.sh` (all 4 owned projects compile/format cleanly; style, tooling, artifact, and 72 ProjectSync tests with 7 Linux-only skips). Graph evaluation and Restore bind the selected SDK's `Microsoft.NETCoreSdk.BundledVersions.props` explicitly so the SDK initializes `NetCoreSdkRoot` (supports SDK 11.0.100 earlier imports; authored properties cannot override either; macOS ProjectSync passes with SDK 10.0.400 and 11.0.100, 61 tests each / 7 skips). Owned SDK bootstrap and Restore disable the CLI MSBuild server ([enabled by default in SDK 11](https://github.com/dotnet/docs/blob/main/docs/core/whats-new/dotnet-11/sdk.md#msbuild-server-enabled-by-default); disabling Roslyn shared compilation alone is insufficient; ambient opt-in cannot override).

Full native graph acceptance passes all **22 slices** and quickstart (offline package SDKs, signed archives, MTP/VSTest, tool replay, independent publication; replay fixtures make copied roots writable for temp `NuGet.Config`; default HTTP-cache fixture isolates macOS LocalApplicationData).

Historical 9.3.0 upgrade passed 29 analysis/integration checks on Linux ARM64 (8.8 compat, SDK facts, workers, compiler selections, recursive-source HTTP recovery, cached HTTPS SDK acquisition with downloader URLs blocked). Current-baseline gate:

```sh
SDK_VERSION_CACHE_URL=http://cache:8080 DYNAMIC_SOURCE_CACHE_URL=http://cache:8080 \
  bash scripts/bazel.sh test \
  //tests/analysis/... \
  //tests/integration:{sdk_versions,quickstart,sdk_locks,recursive_sources,resolved_inputs} \
  --test_output=errors
```

Earlier 481-compilation runtime baseline and historical source-SDK component consumers retain 9.2 qualification; downloaded-SDK runtime slice and current source-SDK producer have separate 9.3 results.

### Native Linux x64 controls

Native Ubuntu 26.04 x64 (SDK **11.0.100**, Bazel **9.3.2**, 4 CPUs / 6 GiB) passed all 4 owned builds/format, 5 style, 81 tooling, 19 artifact, and 63 ProjectSync tests (0 skips), plus 9 standalone broker/publication/transfer/integrity/ownership controls and zero-budget worker preparation.

Historical pre-retirement stopped-seed quickstart consumer (Bazel 9.3.2, fresh base, `--nocache_test_results`, same retired read-only project cache) recovered the graph action, ran its test, and matched all 112 output entries (bytes/modes; 498 GETs, 0 PUTs; qualifies same-host whole-action recovery only). Current Bazel-only action recovery runs without a project cache:

```sh
python3 tests/graph_build/linux_action_recovery.py /tmp/action-recovery \
  --rules "$PWD" --bazel "$PWD/.tools/bin/bazelisk" \
  --expected-revision "$(git rev-parse HEAD)"
```

Cache-reuse fixtures previously assumed mode `0644` (failing under umask `002`); restoring each file's starting mode passes under `022`, `002`, and `077` (SDK inventory unchanged). Run the current input and ownership controls with the declared tools.

```sh
bash scripts/bazel.sh test //tests/suites:graph_input_integrity //tests/suites:graph_output_ownership
bash scripts/bazel.sh test //tests/suites:managed_SyncInputs //tests/suites:managed_SyncContracts
```

#### Native x64 cross-host source recovery

A native producer build on Ubuntu 26.04.1 x64 stopped before its frozen HTTP cache was served to a separate Azure VM (4 vCPUs, 16 GiB). The consumer used Bazel **9.3.2**, a fresh workspace and empty output roots. Input handoffs contained declared inputs, pinned rules and verified acquisition archives, not recovered products or action caches. The downloaded-SDK graph action/project-cache gate is [qualified separately](#cross-host-downloaded-sdk-graph-recovery).

**Source SDK 10.0.100.** Using the [pinned SDK producer](#native-ubuntu-2604-x64-sdk), the consumer recovered all ten build actions, including `SourceSdkBuild`. All 15,623 declared output files matched the producer in content and Unix permissions, including 664 symlink targets. The recovered SDK archive was 578,504,698 bytes (SHA256 `322aefcd7cfcbd4e76625ed86d1c3ae9937559b90f7a9c788e92040228af23db`). The forced smoke test executed and printed `SDK_FROM_SOURCE=10.0.0`.

Recovery took 623.47 s and transferred 4,646,770,550 HTTP response-body bytes in 14,987 successful GETs; the separate forced smoke command took 15.54 s. Preparation of the 13 declared inputs (6,154,224,627 bytes) preceded these timings. All 7,428 cached files were unchanged afterward. These single-run observations include full output materialization.

**Source runtime 10.0.0.** On [rules `7e82ad6f`](https://github.com/keegan-caruso/msbuild-bazel/commit/7e82ad6fe3d19e22be67c569a2c493ed1a785585), the consumer recovered 140 build actions, including every native source producer and managed graph. Exactly one action executed locally: `MSBuildNativeToolchainPackages //native:tools`, whose declared `no-remote` preparation unpacks the native toolchain using host `dpkg-deb`. All 14,996 preparation entries matched the cold producer's bytes, modes and links. All 649 runtime files and modes matched, as did the runtime archive SHA256 `08199700d6f2e5c2bf32c7d3b32ef2294f26adcd4504f8ecb10d828ce92e28f6`. Both `app_test` and `runtime_test` actually executed and passed.

| Runtime phase | Command wall time | HTTP GET 200 responses | Response-body bytes |
| --- | ---: | ---: | ---: |
| Recover app and runtime package | 284.45 s | 29,747 | 5,347,668,317 |
| Force both tests | 177.64 s | 6 | 28,045 |

The runtime cache's 14,104 files / 3,079,201,746 logical bytes were unchanged afterward. Its 10,216-file source handoff preceded timing; transfer and output/cache verification are excluded. Source and consumer HTTP body counters agreed for both products. Both phases of both products had zero misses and zero attempted PUTs. Times include guarded Bazel batch execution and response-handler draining; bytes exclude headers and transport overhead. These are single observations with full output materialization, not paired speedups, RBE, general filesystem hermeticity or byte-reproducibility claims.

The [read-only phase guard](../tests/graph_build/read_only_cache_proxy.py) requires POSIX process groups; its CLI rejects unsupported hosts before starting a command. It rejects writes and stops only its owned Bazel process group before returning an upstream miss. Positive, miss, transport-failure and signal-ignoring-child controls accompany it. `python3 -m unittest discover -s tests/host_tooling -p test_read_only_cache_proxy.py -v` passes six cases on macOS (one native-only skip) and Windows ARM64 (four POSIX-only skips); the latter executes HTTP byte/write controls and verifies that unsupported CLI execution starts no producer. Forced phases use `--nocache_test_results` plus the TestRunner-only `no-remote-cache` modifier, so source-action misses remain prohibited while actual tests execute. The measured guard revision is `f69afb3`.

To repeat the SDK recovery check, prepare the pinned SDK fixture on the consumer. Set `GUARD` to the absolute path of [the read-only proxy](../tests/graph_build/read_only_cache_proxy.py), `CACHE` to the frozen HTTP endpoint, `BAZEL` to the pinned executable, `BASE` to a fresh output base and `OUT` to an existing directory for receipts. From the fixture root, run each phase separately:

```sh
python3 "$GUARD" --cache "$CACHE" --report "$OUT/recover.json" -- \
  "$BAZEL" --batch --output_base="$BASE" --ignore_all_rc_files build //:smoke \
  --disk_cache= --remote_download_outputs=all --experimental_remote_require_cached \
  --execution_log_json_file="$OUT/build.json"
python3 "$GUARD" --cache "$CACHE" --phase smoke --report "$OUT/smoke.json" -- \
  "$BAZEL" --batch --output_base="$BASE" --ignore_all_rc_files test //:smoke \
  --disk_cache= --nocache_test_results --modify_execution_info=TestRunner=+no-remote-cache \
  --execution_log_json_file="$OUT/test.json"
```

For runtime recovery, use the [pinned native x64 source-to-app recipe](../examples/source-runtime-app/README.md#native-linux-x64). Close the producer's inputs and retain its seed inventory with [the product recovery helper](../tests/graph_build/upstream/runtime_product_recovery.py), then transfer that input-only closure and the pinned rules to the independent consumer. Set `RULES`, `BASE`, `USER_ROOT`, `ACQUISITION` and `OUT` to consumer-local paths; `BASE` and `USER_ROOT` start empty, and `ACQUISITION` contains only verified repository download archives. From the transferred workspace:

```sh
python3 "$GUARD" --cache "$CACHE" --report "$OUT/recover.json" -- \
  "$BAZEL" --batch --output_base="$BASE" --output_user_root="$USER_ROOT" \
  --ignore_all_rc_files build //:app //:runtime_package \
  --override_module=rules_msbuild="$RULES" --jobs=1 \
  --strategy=MSBuildGraph=linux-sandbox --disk_cache= \
  --repository_cache="$ACQUISITION" --repo_contents_cache= --remote_download_outputs=all \
  --execution_log_json_file="$OUT/build.json"
python3 "$GUARD" --cache "$CACHE" --phase forced-tests --report "$OUT/tests.json" -- \
  "$BAZEL" --batch --output_base="$BASE" --output_user_root="$USER_ROOT" \
  --ignore_all_rc_files test //:app_test //:runtime_test \
  --override_module=rules_msbuild="$RULES" --jobs=1 \
  --strategy=MSBuildGraph=linux-sandbox --disk_cache= \
  --repository_cache="$ACQUISITION" --repo_contents_cache= --remote_download_outputs=all \
  --nocache_test_results --modify_execution_info=TestRunner=+no-remote-cache \
  --execution_log_json_file="$OUT/test.json"
```

These runtime tests require the exact generic amd64 Bubblewrap binary [recorded with the native product](#complete-source-runtime-product). The measured consumer bound it read-only at `/usr/bin/bwrap` in a private mount namespace and dropped to UID/GID 1000 before Bazel; the live system package was unchanged. Inspect every build spawn: only the documented toolchain unpack may execute locally. Check producer/consumer file and archive parity, and require distinct real `app_test` and `runtime_test` spawns in the forced phase. The product helper's mnemonic checks alone do not exclude extra local execution.

### SDK 11 platform qualification

SDK **11.0.100** / runtime **11.0.0** and Bazel **9.3.2**:

| Environment | Observed scope |
| --- | --- |
| Native macOS ARM64 | Owned build/format/tests, all 22 graph acceptance slices, Bazel quickstart test. |
| Ubuntu 26.04 ARM64, 4 CPUs / 6 GiB | Owned checks (all 61 ProjectSync controls at that rev), real broker lifetime/prep, cached/uncached workers, evaluation worker, quickstart, automatic worker defaults (body edit: 2 hits / 1 compile). |
| Ubuntu 26.04 AMD64 under Rosetta, 4 CPUs / 6 GiB | Prebuilt toolchain image, public quickstart sync/check, greeting, forced executable test. |
| Native Ubuntu 26.04 x64, 4 CPUs / 6 GiB | Full owned gate (0 skips), 9 broker/transfer/input controls, stopped-seed fresh-output HTTP graph recovery with forced test and 0 consumer PUTs. |
| Ubuntu 26.04 ARM64 dotnet/runtime graph, 4 CPUs / 12 GiB | Official source-to-app setup, managed compilation, runtime packaging, 2 forced tests, retained host launcher (upstream product remains .NET 10; see [product qualification](#complete-source-runtime-product)). |
| Ubuntu 26.04 ARM64 VMR source producer, 4 CPUs / 8 GiB | Built SDK 11.0.100 + runtime 11.0.0, built/ran net11.0 app; separate ARM64 guest ran probe on SDK-derived and standalone runtimes ([VMR qualification](#net-11-vmr-on-ubuntu-arm64)). |

Rosetta integration-test archive helper fails in GNU tar following Bazel symlinks (`Function not implemented`); direct quickstart passes without it (separate from `libarchive` extraction). Retained source-built SDK 10.0.100 and NativeAOT keep their own pins.

### Downloaded SDK platforms

Downloaded-SDK controls passed on native Linux ARM64 and Linux x64 **under Apple Rosetta**: 29 analysis/integration checks (8.8.0 / 9.3.0) + 21 SDK/runtime repo controls (SDK selection/locks, quickstart, Web/Razor Build/test/Publish + HTTP recovery, cached/uncached workers, body/API edits, raw parity; Web fixture verifies arch):

```sh
SDK_WEB_CACHE_URL=http://cache:8080 bash scripts/bazel.sh test \
  //tests/analysis/... \
  //tests/integration:{quickstart,sdk_locks,sdk_policies,sdk_web} \
  --test_output=errors
python3 -m unittest discover -s tests/sdk_repository -v
```

Rosetta controls establish emulated x64 behavior only. Current native x64 coverage: [SDK 11 matrix](#sdk-11-platform-qualification), [source-runtime](#complete-source-runtime-product), and [source-SDK](#native-ubuntu-2604-x64-sdk) (whole upstream graphs remain unqualified).

Native macOS ARM64 passed `//tests/integration:{quickstart,native_sdk}` (8.8.0 / 9.3.0, SDK **10.0.400**: catalog packages, Razor/Publish, app/tests, body/API ref checks, sync/check, strict-lock consumer; ordinary sandboxed actions, remote off) and all 24 SDK/runtime repo controls (9.3; also passed on Linux ARM64; `native_sdk` ready for native x64 but unrun in SDK 11 matrix).

### Project qualification cache

Bazel caches declared sync preparation. See [graph caching](api.md#graph-caching) for current options. The [qualification, replay and Build-seed experiments](https://github.com/keegan-caruso/msbuild-bazel/blob/a7c86358984de8c60915fca651fb8a525895a0f3/docs/support.md#project-qualification-cache) require the pre-retirement revision.

### Downloaded SDK and runtime sources

Public `dotnet.sdk(version="10.0.400")` → NuGet update/check → offline sync/check passed on runtime v10.0.0 (Linux ARM64, Bazel 9.3.0; retains out-of-process `Runtime="NET"` tasks):

| Slice | Configurations / compilations | Archives / native locks | Compiled files matched |
| --- | ---: | ---: | ---: |
| Four managed roots | 182 / 163 | 106 / 91 | 1,447 |
| 39 roots / eight suites | 543 / 481 | 141 / 265 | 3,622 |

Both passed paired body/API parity, compiler-workset controls, and stopped-producer recovery (normal Restore + graph hits, then forced HTTP hits with 0 compilations and identical bytes/modes). Large slice consumer runs app + 8 suites after normal hits and after forced **481 HTTP hits / 0 compilations**, matching **10,780 files/modes**, **118,952 passed / 64 skipped** cases, and source-runtime hashes (test caching off; see [measurements](performance.md#large-downloaded-sdk-graph) and [CI demo](performance.md#runtime-ci-demo)). Clean setup, interrupted resume, and post-deletion recovery pass on Linux ARM64. Batched layouts (`msbuild_graph_layouts`) passed 8.8.0 / 9.3.0 (1 action replacing 124 host exports, matching 490 files/modes; stopped-producer recovered **186 build actions + 9 test results**, body/API ran all 9 tests with **6 / 17** compilations). Bounded slice only (not full runtime repo, full source SDK, Linux x64, or RBE).

### NuGet inventories

All suites below passed on Linux ARM64 (Bazel **8.8.0 / 9.3.0**, SDK **10.0.400**, NuGet.org V3, standard lockfiles; see [API](api.md#nuget-updates)):

- `solutions` / `solutions_remote`: `.sln`/`.slnx` update, strict locks, offline sync/test, DLL parity, mappings/exclusions/deps, stale rejection, 4-project 0-compile recovery (single solutions without custom hooks).
- `nuget_update`: explicit update/check, offline locks, app/Razor/Publish, corrupt/malformed rejection, lock preservation on failure (also passed macOS ARM64 / 9.3).
- Generated Pack and Publish ownership on macOS ARM64. With SDK **11.0.100**, `python3 tests/graph_build/packaging_outputs.py` passed cold export, byte-identical clean project-cache replay and Build handoff for the default NuGet path, a shared package directory, versionless and normalized versions, both symbol formats and a custom publish tree. The same fixture targeting **net10.0** passed with SDK **10.0.400**. A separate Bazel **9.3.3** probe exported the default package, a package inside the framework directory and a custom publish DLL. Bazel reported successful completion before a macOS `sysctl` denial at shutdown. Linux worker execution was outside this check.
- `PrivateAssets` through Pack: with SDK **11.0.100** on macOS ARM64 and the full Ubuntu 26.04 ARM64 VMR SDK, graph Pack matched the raw SDK nuspec dependency metadata. An empty-cache offline consumer restored only the exported library, its public dependency, and its runtime-only dependency (`PrivateAssets="compile"`). It called the public API, loaded the runtime-only assembly, and failed compilation against either restricted API. `PrivateAssets="all"` omitted the dependency entirely. Pack replay restored the identical archive. Run `python3 tests/graph_build/private_assets.py` with the Release GraphBuild runner and `RULES_MSBUILD_DOTNET_ROOT` set to the SDK.
- `nuget_graph`: central versions, transitive Options, multi-TFM Newtonsoft, packaged CA1822 (config-only toggle without sync), strict-lock offline consumer, `ProjectInstance` inner-TFM skipping, workspace-bounded SDK discovery (31 sync controls), HTTP graph recovery (catalog also passed macOS + 9.3→8.8 contract check).
- `nuget_hierarchy`: config inheritance/clears, disabled sources, nested mappings, attestation, outside-config rejection, Traversal/NoTargets HTTP recovery (also passed macOS ARM64 / 9.3).
- `nuget_configured` & `nuget_shared_projects`: shared/entry properties, all-TFM locks, escaped values, shared-dir project locks, drift/collision rejection.
- `nuget_sdks`: Traversal **4.1.82** / NoTargets **3.7.0 → 3.7.56**, global/inline selection, invalidation, offline HTTP recovery.
- `il_sdk`, `arcade_sdk`, `*_remote`: generated inventories, Build/Publish (and Arcade Pack) parity, edits, failure recovery, 2-project 0-compile HTTP recovery; IL **10.0.0-rtm.25509.106** (ILAsm/ILDasm), Arcade **10.0.0-beta.25509.106**.

Reproduce: `SDK_WEB_CACHE_URL=http://cache:8080 bash scripts/bazel.sh test //tests/integration:{nuget_update,nuget_graph,nuget_sdks,native_sdk,catalog_web,sdk_policies} --test_output=errors`.

### Downloaded runtimes

Active fixtures compile net10.0 with SDK 10.0.302: runtime locks test 9.0.20 (older-major reject), 10.0.12 (match), and 11.0.0 (default reject / `RollForward=Major` pass); ASP.NET tests CoreCLR/ASP.NET 10.0.12 and ASP.NET 11.0.0 (require fresh qualification).

Historical SDK **9.0.318** (Linux ARM64, 8.8.0 / 9.3.0; 25 analysis/integration checks + 17 repo controls) qualified net9.0 CoreCLR (**9.0.20** match, **8.0.31 / 10.0.12** default reject, **10.0.12** `RollForward=Major`) and ASP.NET (CoreCLR-only/cross-major reject, composite/targeting-pack exclusion, whole-action + forced 3-hit / 0-compile HTTP recovery, metadata-free blocked-URL acquisition on 9.3):

```sh
RUNTIME_CACHE_URL=http://cache:8080 \
  bash scripts/bazel.sh test //tests/analysis/... \
  //tests/integration:{aspnet_runtimes,runtime_locks,sdk_locks,quickstart} \
  --test_output=errors
python3 -m unittest discover -s tests/sdk_repository -v
```

Small managed fixtures on one host; other shared frameworks need a complete declared layout (see [runtime configuration](api.md#runtimes)).

### Graph executable and test launchers

The [executable smoke test](../tests/graph_build/executable_smoke.py) checks the declared .NET host and CoreLib, argument forwarding, expected exit codes, and failures for missing hosts. On macOS ARM64, `python3 tests/graph_build/executable_launcher.py` verified stdin/pipe, descendant cancellation, collisions, and output dirs; a Bazel binary returned 100 via dotnet/runtime v11.0.0 CoreRun (`expected_exit_code = 100`).

On Linux ARM64, `python3 tests/graph_build/protocols.py` (ordinary + `--graph-worker` + mixed-runtime .NET 11.0.0 adapter / .NET 10.0.10 test CoreLib) passed MTP and VSTest pass, failure, filtered, empty-selection, and dep-edit cases. On macOS, the protocol adapter built/tested on SDKs 10.0.400 and 11.0.100, and a .NET 11 adapter launched a .NET 10 app on 10.0.11.

### Graph inputs

- `bash scripts/bazel.sh test //tests/suites:managed_SyncContracts` on macOS ARM64 with case-insensitive APFS verified that a default item named `Directory.Build.Props` and MSBuild's `Directory.Build.props` import produce a single graph input with the authored spelling. Sync also checks this spelling for `Directory.Build.targets`. The test exercises distinct files only on case-sensitive volumes.

- `//tests/integration:preparation` (Linux ARM64, 8.8.0 / 9.3.0): shared multi-root offline Restore, root hooks, escaped/per-root props, all-TFM Restore, parallel private Build (≤4 nodes, CPU-bounded; see [measurements](performance.md#parallel-compiler-qualification)).
- `//tests/integration:cached_sync` (Linux ARM64, SDK 10.0.400, 8.8.0 / 9.3.0): declared-source prep, cached checks, invalidation, shell tasks, directory producers (rejecting authored links), and stopped-producer strict-lock recovery (4-project, runtime-bootstrap, 543-config managed, and live runtime/JIT handoff with **227 remote hits / 0 executions**, 5 native producers, 6 JIT tests, forced 9-hit / 0-compile JIT recovery via `runtime_jit_public_consumer.py --preparation-base=BASE`; see [cached preparation](performance.md#cached-preparation); RBE unqualified).
- `//tests/integration:source_globs`, `:dynamic_sources`, `:recursive_sources` (Linux ARM64, 8.8.0 / 9.2.0): body edits, add/remove/rename/empty sets without sync/Restore (recursive covers new subdirs and `bazel-*` filenames), 3-eval reuse on body edits, membership reset, guard rejections, and HTTP recovery (`DYNAMIC_SOURCE_CACHE_URL`; small fixture on one host).

<a id="traversal-projects"></a>

Traversal coordinators keep Restore state without emitting assemblies (reject dynamic skipping, per-ref target overrides, `TraversalPublishGlobalProperties`; use conditional refs + explicit props). NoTargets requires reviewed tasks and `outputFiles` (Build only). IL requires locked ILAsm/ILDasm (`IlasmFlags=-DET`; hashes impl without ref assembly). Arcade requires implicit packages, explicit version/repo inputs, `OfficialBuildId` for shipping, `GeneratePackageOnBuild=false` for cold Pack (ambient Git/Helix/full native Arcade unqualified).

### .NET 10 VMR on Ubuntu ARM64

Coarse producer rebuilt pinned .NET 10 VMR on Ubuntu 26.04 ARM64 / Clang 18.1.8 / Bazel **9.3.2** → SDK **10.0.100** + Core/ASP.NET **10.0.0** (controller SDK 10.0.400; upstream bootstrap SDK/artifacts declared; [native overlay](../tests/source_sdk/native_overlay/README.md) records Ubuntu 26 / LLVM 18 packages and sealed root hash). Stopped-producer fresh read-only consumer recovered `SourceSdkBuild`, layouts, and graph over HTTP (matching hash, **0 PUTs**, unchanged cache bytes), then ran body/API edits and forced smoke without rebuilding SDK. Cold consumer against SDK 11 migration candidate passed Pack, Razor, Publish/run, and identity checks using only this archive (no StaticWebAssets supplement; see [method/pins](performance.md#source-sdk-production-and-recovery)).

[Producer](../tests/source_sdk/source_action_prepare.py), [recovery driver](../tests/source_sdk/source_action_recovery.py), and [consumer controls](../tests/source_sdk/consumer_scenarios.py) require declared bootstrap inputs. Successful `result.tar` defaults to last 65,536 bytes each of prep/build logs + timing/SDK info (`--full-diagnostics` retains full logs and `artifacts/log`, changing action identity; failure logs always appear in action output). See [quick start](../examples/quickstart/README.md#source-built-sdk). Older-glibc deployment, signing, and full upstream parity remain unqualified.

### Native Ubuntu 26.04 x64 SDK

Coarse producer passes on native Ubuntu **26.04 x64**, Clang **18.1.8**, Bazel **9.3.2** ([rules `de47cfe1`](https://github.com/keegan-caruso/msbuild-bazel/commit/de47cfe1df06e6ec82d14aff56425af6e6227b93)): VMR `b0f34d51fccc69fd334253924abd8d6853fad7aa` → SDK **10.0.100** + Core/ASP.NET **10.0.0** (`ubuntu.26.04-x64`; [recipe](../tests/source_sdk/LINUX_X64.md), [pins](../tests/source_sdk/pin-linux-x64.json), controller SDK 10.0.400, unchanged VMR bootstrap project + [IdentityModel patch](../tests/source_sdk/patches/identitymodel-file-version.patch)). Fresh output base runs **1 uncached `SourceSdkBuild`**, then smoke, generated-package (`42`), Razor HTML, and Publish/run (`SOURCE_SDK_PUBLISH`) with no further source build:

| Native product | Archive bytes | SHA256 |
| --- | ---: | --- |
| Smoke-first direct producer and consumers | 578475269 | `1ead53dd86c9cf61fdeff9836e618b2fddb555ac0df5547f8f89203a71caff4c` |
| Earlier source producer, verified by a separate exact-archive consumer handoff | 578486969 | `e4415b51444d2c85652f6e061f31c001cdd77e9f60e2bc9548167c8f50abb924` |

Earlier product (`b26d759cc0abde7e9e0365742e2eb943db958d37`) also passed all consumer checks with archive declared as input (0 source actions; separate observations, no byte-reproducibility/speedup claim). Prerequisites: host GCC/G++, pinned bootstrap tools, Python/`dpkg-deb`, case-sensitive FS, nested namespaces, catalogued native closure; `--system-bwrap` requires root-owned packaged Bubblewrap **0.11.1-1ubuntu0.3** generic amd64 (`523da3e7399044be5163aee6f57a77a6bef7454376e28f0a0627920bae1b76b6`; `amd64v3` bytes differ). SDK root declares UID/GID 0 and **1000** (home `/tmp`; unresolved caller IDs rejected; `test_sdk_accounts.py` passes; arbitrary UIDs unqualified). Component scheduling, older-glibc, RBE, signing, and upstream test parity remain unqualified for x64.

On [rules `a0774a86`](https://github.com/keegan-caruso/msbuild-bazel/commit/a0774a863749e41b1d3d3605d5fd4723123846b6), a native x64 SDK producer seeded an empty HTTP cache and stopped. A fresh input-only consumer on the **same host** recovered all 10 actions, including `SourceSdkBuild`, with zero executions and zero attempted PUTs. The recovered 578,504,698-byte SDK archive matched the producer (SHA256 `322aefcd7cfcbd4e76625ed86d1c3ae9937559b90f7a9c788e92040228af23db`). A separate forced smoke test executed and printed `SDK_FROM_SOURCE=10.0.0`. In this single run the cold seed took 3,423 s, recovery took 522 s, and the forced smoke test took 11 s.

The [NativeAOT Publish fixture](../tests/source_sdk/native_aot_x64/README.md) uses the retained source-built SDK **10.0.100** (SHA-256 `322aefcd7cfcbd4e76625ed86d1c3ae9937559b90f7a9c788e92040228af23db`) and its bundled ILCompiler, ILLink, and NativeAOT packs for `ubuntu.26.04-x64`. On native Ubuntu 26.04 x64, graph Publish used declared Clang and LLD **18.1.8** (native archive SHA-256 `84373f449ce597c6b467db1fd77ca9deb04d20b28440fedaf938800ee486410b`). The exported package yielded a standalone x86-64 ELF that reported dynamic code disabled when run from an empty directory with no .NET runtime supplied.

### Historical consumers and NativeAOT

Earlier Bazel 9.2 component consumers used Ubuntu 22.04 + StaticWebAssets supplement ([producer](../tests/source_sdk/component_graph_prepare.py), [pins](../tests/source_sdk/pin.json)); separate Bazel 9.3.2 retained-archive control passed ([results](performance.md#retained-source-sdk-consumer-recovery)).

Graph NativeAOT Build/Publish/run, body edits, missing-compiler rejection, and independent 1-hit / 0-compile ELF-exact recovery passed historically on Linux ARM64 with the retired LLVM 14 catalog (downloaded AOT packs + declared tools only; not source-built AOT or RBE). Active SDK consumer driver: [SDK consumers](../tests/source_sdk/consumer_scenarios.py).

### Runtime and cache evidence

Runtime and source-SDK native qualification share `tests/runtime/NativeBuild.cs.txt` (`--sdk-archive` / `--sdk-layout` for SDK components). Ubuntu 26.04 ARM64 / SDK **11.0.100** passed 26 Bubblewrap differential controls (byte-identical archives/layouts/modes, staging, overrides, errors, cleanup; declared and packaged launchers). Explicit `--system-bwrap` verifies root ownership via Linux `statx` (non-symlinks `/`, `/usr`, `/usr/bin`, launcher; not group/other writable; executable + SHA-256 match; `NativeBuild.SelectSandbox` probe passed on Ubuntu 26.04 ARM64 / SDK **10.0.400** even with `/usr/bin/stat` symlinked to Rust coreutils).

Managed runtime fixture (**260 paths / 543 configs / 481 compilations / 39 roots**, Linux ARM64, Bazel 9.2.0) passed **118,952 tests, 64 skips, 0 failures**. Complete compiler inventories compile **1 / 47** projects on LINQ body/API edits (matching **2,814 required files**); generic sync captures all **2,970** compiler selections. `resolved_inputs`, `resolved_package_copies`, `resolved_il_sdk` (8.8.0 / 9.2.0; plus `resolved_inputs` and `restore_inputs` on 8.8 / 9.3) pass static role snapshotting, direct-edge analyzer assignment, build-only producer edits without Restore, and 20 sync rejection controls. Normal remote recovery hits Restore + graph; forced stopped-producer recovery yields **481 hits / 0 compilations** matching **9,972 files/modes** (Traversal, NoTargets, Worker, IL, Arcade also passed Bazel-cache-off HTTP recovery; see [performance](performance.md)).

#### Unchanged JIT tests

Six runtime v10.0.0 tests pass on source-built corerun (Linux ARM64, 4 CPUs / 6 GiB, SDK **10.0.400**, Bazel **8.8.0 / 9.3.0**):

| Project | Behavior |
| --- | --- |
| `CodeGenBringUpTests/Add1_ro` | Arithmetic |
| `CodeGenBringUpTests/Switch_ro` | Control flow |
| `CodeGenBringUpTests/FactorialRec_ro` | Recursion |
| `CodeGenBringUpTests/ArrayExc_ro` | Exception handling |
| `Generics/ConstrainedCall/vt1_cs_ro` | Constrained generic calls |
| `Directed/PREFIX/PrimitiveVT/callconv1_PREFIX_cs_ro` | Cross-assembly value-type calls through `helper.csproj` |

All **36 DLL/PDBs** and **69 deployed files** match raw bytes; raw binaries run SDK-absent. Edits: body **8 hits / 1 compile**, generator **2 / 7**, helper body/API **7 / 2** (`--compiler-references` binds `helper/helper.dll`), codes **100 / 101** preserved, 36 sync controls pass. Stopped-producer consumer (27 MB source bundle, action/disk/test caches off) recovered **9 HTTP snapshots / 0 compilations** and ran all 6 tests (deployment project reruns without emitting an assembly). Reproduce (set `RULES_MSBUILD_PROJECT_CACHE_URL`; fixture maps `Microsoft.Diagnostics.NETCore.Client` to `dotnet-public`; inspect boundary with `runtime_jit_reference_probe.py RAW_RESULTS SDK_ROOT REPORT.json`):

```sh
python3 tests/graph_build/upstream/runtime_jit_public_prepare.py \
  SOURCE_ARCHIVE OUTPUT --source-products=SOURCE_PRODUCTS \
  --seed-report=PRODUCER_SEED --host-space-path=HOST_BIND \
  --cases=tests/graph_build/upstream/runtime_jit_cases.json --compiler-references
python3 tests/graph_build/upstream/runtime_jit_raw.py \
  SOURCE_ARCHIVE PINNED_FEED SOURCE_REFS RAW_RESULTS \
  --native-inventory=OUTPUT/workspace/nuget.lock.json \
  --cases=tests/graph_build/upstream/runtime_jit_cases.json
python3 tests/graph_build/upstream/runtime_jit_public.py OUTPUT/workspace RESULTS \
  --output-base=OUTPUT/bazel --raw=RAW_RESULTS/workspace --host-space-path=HOST_BIND
```

Independent recovery: `runtime_jit_public_consumer.py OUTPUT RESULTS/seed.json FRESH`, relocate, stop producer, rerun qualifier with `--seed-report=FRESH/seed.json` and fresh `--output-base`.

Runtime demo checkpoints preserve ordinary permissions and internal hardlinks while stripping special bits (`test_runtime_demo_setup.py` passes all 11 controls on Ubuntu 26.04 / Python 3.14.4 under umasks `022`, `002`, `077`).

#### Complete source-runtime product

Newer bootstrap SDKs select net10 targeting pack versions from bundled SDK props; the app graph declares only those packages from the verified NuGet lock and records their archive hashes (portable controls cover selection, SDK 10 no-package path, and mismatch rejection).

[Source-to-app workflow](../examples/source-runtime-app/README.md) builds an unsigned IL developer runtime (**172 managed assemblies** + **16 native files**: globalization, network security, standalone GCs, debugging libs, `createdump`; keeps upstream licenses and provenance; no signing/ReadyToRun/release-pack parity). On Apple silicon, `--worker-memory-gib` sets worker memory (default 8 GiB; use **12 GiB** for SDK 11 since 8 GiB OOMed; 2-CPU / 512-MiB probe verified mounted socket, relay restart, and TLS HTTPS status):

```sh
python3 scripts/setup-source-runtime.py OUTPUT --worker-memory-gib 12
bash OUTPUT/run.sh --describe-runtime --verify-product
```

Source prep applies one reviewed linker adaptation before discovery (`StringBuilder.Append(new string(character, count))` → `Append(character, count)` for SDK 11 CA1830; original hash checked before adaptation, resume verifies transformed bytes). Current producers require Ubuntu 26.04 ARM64 or x64 with LLVM/Clang **18.1.8** and glibc 2.43 (older-glibc deployment and RBE unqualified; the former Ubuntu 22.04 manual CI workflow and LLVM 14 NativeAOT catalog have been removed). Declared-environment probe (`python3 tests/runtime/environment_probe.py FRESH_OUTPUT --source-archive PINNED_SOURCE`) passed in a 6 GiB ARM64 guest (194 packages, Ubuntu 26.04, Clang 18.1.8, GNU coreutils 9.7).

Qualification runs (all verify 172 framework members, bytes/modes, archive contents, SDK-absent execution, and missing-CoreCLR rejection):
- **Native Ubuntu 26.04 x64** (rules `7e82ad6fe3d19e22be67c569a2c493ed1a785585`, runtime **10.0.0** `60629d14374c56f1cb51819049ad1fa529307f8d`, SDK **11.0.100**, Bazel **9.3.2**, Clang **18.1.8**, 6-CPU / 22-GiB controller, .NET 4 CPUs, `-numproc 4`, `--jobs=1`): built 3 native producers + **631 configs / 563 compilations** (121 archives / 320 locks); resumed after deadline to pass 2/2 forced tests; `runtime-linux-x64.tar.gz` SHA-256 `08199700d6f2e5c2bf32c7d3b32ef2294f26adcd4504f8ecb10d828ce92e28f6` (same-host only; `--system-bwrap` requires exact generic `amd64` `0.11.1-1ubuntu0.3`, not `amd64v3`; host GCC/G++ needed for `rules_pkg`/`rules_cc`; see [guide](../examples/source-runtime-app/README.md#native-linux-x64) and [x64 SDK](#native-ubuntu-2604-x64-sdk)).
  - **Stopped-producer HTTP recovery on the same native host.** An input-only consumer recovered 140 build actions, including all three native producers and all three managed graphs. Bazel locally unpacked the declared native toolchain (`//native:tools` uses `no-remote`); its 14,996 entries matched the producer. All 649 runtime files and their modes matched, as did the archive SHA above. Recovery took 70.90 s and downloaded 5,347,668,317 HTTP response-body bytes. Both forced tests then ran in 21.70 s and downloaded another 29,001 bytes. The build had zero HTTP misses. Generating the forced test’s XML output had one cache miss. The consumer attempted zero PUTs throughout. These are single observations.
  - Reproduce with the [native HTTP recovery driver](../tests/graph_build/upstream/runtime_http_recovery.py) against the pinned [prepared x64 workspace](../examples/source-runtime-app/README.md#native-linux-x64). Its `--system-bwrap` test requires the exact generic amd64 binary (SHA256 `523da3e7399044be5163aee6f57a77a6bef7454376e28f0a0627920bae1b76b6`). The cold build produced the runtime, but its runtime test rejected a different installed binary. The passing consumer ran with the pinned binary mounted at `/usr/bin/bwrap` in a private mount namespace.

    ```sh
    python3 tests/graph_build/upstream/runtime_http_recovery.py "$SETUP/workspace" "$FRESH" \
      --rules "$PINNED_RULES" --expected-revision 7e82ad6fe3d19e22be67c569a2c493ed1a785585 \
      --bazel "$BAZELISK" --repository-cache "$REPO_CACHE" --distdir "$SETUP/downloads/nuget-dist"
    ```

- **Ubuntu 26.04 ARM64 SDK 11** (4 CPUs / **12 GiB**, Bazel **9.3.2**, Apple Container **1.7.1** / init **0.54.0**): compiled graph, assembled 649-file archive SHA-256 `aaecfc189f42d0793acc273199ad50d46aa873b765ad4d21741291df27bf3f3f`, passed both forced tests + retained host launcher (0 OOM). With producer stopped, a fresh consumer on a second Mac (Container 1.7.1 / init 0.54.0) passed read-only recovery (all 3 graph actions, Restore, 3 native producers, version gen hit with misses prohibited; both tests ran; 649 files + archive matched; **27,622 GETs / 0 PUTs**).
- **Ubuntu 26.04 ARM64 SDK 10** (4 CPUs / 8 GiB, SDK **10.0.400**, Bazel **9.3.2**, Clang **18.1.8**): 563 misses / 0 project hits; resumed after host interruption reusing cached native outputs; 22 MiB archive SHA-256 `5bc7ec87952a0062eaaf991e7a04fd8b090e4f73c95139d7ea96db2a71d0d3a6` ([phases](performance.md#source-runtime-product)).
- **Historical Ubuntu 22.04 ARM64** (4 CPUs / 8 GiB, SDK **10.0.400**, Bazel **9.3.0**): 631 configs / 563 compilations, 119 archives, 320 locks; stopped-producer consumer recovered all **649 runtime files** + archive (package extraction sole local action) and source-only consumer recovered `MSBuildSyncPrepare` (122 remote hits / 0 executions; [timings](performance.md#source-runtime-product)). For compiling with a source-built **SDK**, see [quick start](../examples/quickstart/README.md#source-built-sdk).

#### Declared native preparation

Source selection, 3 version files, shared source archives, and tool trees are Bazel outputs. ARM64 uses 194 hash-locked Ubuntu 26.04 packages; x64 uses [native-packages-x64.json](../tests/runtime/native-packages-x64.json) (incl. compiler-rt) and [native-packages-sdk-x64.json](../tests/runtime/native-packages-sdk-x64.json) referencing [shared x64 records](../tests/runtime/native-packages-shared-x64.json) by name + canonical JSON SHA-256 (assembler writes expanded catalog for provenance). Clang/LLD/LLVM pinned to `1:18.1.8-20ubuntu8`; explicit aliases replace package scripts (`Etc/UTC` for `/etc/localtime`); extraction uses host `dpkg-deb`, compilation uses declared tool FS.

Historical `//tests/integration:native_preparation` (8.8 / 9.3, Ubuntu 22.04) verified suffixless URLs, body/version invalidation, Brotli nested BUILD, failure recovery, link-preserving archives (**7,806 members** matched), and downloader-off / experimental HTTP repo-contents recovery (producers: `//native:{runtime_coreclr,runtime_libraries,runtime_host}`).

#### Connected source-runtime workflow

Prepare (qualified Linux ARM64 container, nested namespaces, Python, download access, 12 GiB headroom; `--resume` validates inputs; pins `Microsoft.TestPlatform.ObjectModel` to `dotnet-public`):

```sh
python3 tests/graph_build/upstream/runtime_checkout_prepare.py SOURCE_ARCHIVE PREPARATION \
  --toolchain=NATIVE_TOOLCHAIN_TAR --toolchain-sha256=TOOLCHAIN_SHA256 \
  --sandbox=BWRAP --sandbox-sha256=BWRAP_SHA256 --host-space-path=HOST_BIND
```

Runs public NuGet update/check + sync/check for **543 configs / 481 compilations**, generates 5 native producers (byte-exact archives), and syncs the 6-test JIT graph (`@jit_source_runtime//:references` and `:host`; `bazel test //:jit_tests` needs no intermediate `source-products.tar.gz`; existing producer can connect via `runtime_jit_public_prepare.py --source-producer=WORKSPACE --cases=tests/graph_build/upstream/runtime_jit_cases.json --compiler-references --host-space-path=HOST_BIND`).

Stopped-producer Bazel 9.3 consumer remotely recovered Restore, managed graphs, and 5 native actions and ran all 6 tests; forcing JIT graph recovered **9 HTTP snapshots / 0 compilations** and reran tests. Reproduce: `runtime_jit_live.py OUTPUT RESULTS --output-base=OUTPUT/bazel --bounded-seed=BOUNDED_RESULTS/seed.json --host-space-path=HOST_BIND`, close with `runtime_jit_public_consumer.py OUTPUT RESULTS/seed.json FRESH`, relocate and stop producer, then run `runtime_jit_live.py FRESH RESULTS --output-base=FRESH_BASE --seed-report=FRESH/seed.json --host-space-path=HOST_BIND`. Connected edits rerun all 6 tests (`build_inputs` on 138 ref files keeps JIT Restore across API edits; **2,908 Restore files** match):

| Edit | Runtime compilations | JIT compilations | Native actions | Restore actions |
| --- | ---: | ---: | ---: | ---: |
| Pipelines body | 6 | 0 | 0 | 0 |
| Pipelines API | 17 | 9 | 0 | 0 |
| Native version marker | 0 | 0 | 1 | 0 |

Body preserves ref/JIT bytes; native changes only `libSystem.Native.so`; restoring recovers original bytes/modes (0 executions); fresh machine recovered API-edited closure with producer stopped (0 build/Restore executions, 6 test runs; correctness controls, not paired timings):

```sh
python3 tests/graph_build/upstream/runtime_jit_connected_edits.py OUTPUT RESULTS \
  --output-base=OUTPUT/bazel --host-space-path=HOST_BIND \
  --case=api --close-api=EDITED_INPUTS
# Relocate EDITED_INPUTS, stop the producer; use a fresh output base:
python3 tests/graph_build/upstream/runtime_jit_connected_edits.py EDITED_INPUTS RECOVERY \
  --output-base=FRESH_BASE --host-space-path=HOST_BIND --recover=EDITED_INPUTS/seed.json
```

Omit `--case` for body + API + native. Bounded graph only (no full repo bootstrap, signing, native toolchain bootstrap, other archs, or RBE).

### Project-cache publication

The [publication, streaming and snapshot materialization controls](https://github.com/keegan-caruso/msbuild-bazel/blob/a7c86358984de8c60915fca651fb8a525895a0f3/docs/support.md#project-cache-publication) apply to the retired project store. For Bazel HTTP recovery see [cross-host qualification](#cross-host-downloaded-sdk-graph-recovery).
