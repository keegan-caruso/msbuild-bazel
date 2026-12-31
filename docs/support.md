# Support and limits

The downloaded toolchain uses Bazel **9.4.0**, .NET SDK **11.0.101**, runtime **11.0.1**, and [native-v0.1.1](https://github.com/keegan-caruso/msbuild-bazel/releases/tag/native-v0.1.1) helpers. The [source SDK](api.md#build-sdk-110101-from-source) targets the same SDK and runtime versions. Full pre-retirement and earlier Bazel 8.8–9.3.2 logs are preserved at pinned revision [`890ad4d6`](https://github.com/keegan-caruso/msbuild-bazel/blob/890ad4d6/docs/support.md).

The [pin checks](#contributor-bootstrap-on-macos-and-ubuntu-arm64) cover macOS ARM64. The matrix also includes earlier results on the versions recorded below.

## Current support matrix

| Execution host | Downloaded SDK builds & tests | Native AOT helpers | Cache & remote execution | Source SDK & runtime | Key limits |
| --- | --- | --- | --- | --- | --- |
| **macOS ARM64** | Qualified (`acceptance.py`, `init`, MTP/VSTest, sharding, Coverlet, Avalonia, Blazor WASM, Zed/watch) | Qualified (`native-v0.1.1`) | Local & HTTP action cache, [Linux RBE](#macos-client-with-debian-arm64-workers) | Host for Apple Container Linux ARM64 guests | Linux checks run in an ARM64 guest |
| **Ubuntu 26.04 ARM64** | Qualified (`//tests/integration`, Pack/Publish) | Qualified (`native-v0.1.1`) | Local, cross-host HTTP recovery, RBE (NativeLink) | Qualified (.NET 11 VMR full & component SDK, F#/VB, standalone CoreCLR 10/11 & ASP.NET Core 11, developer packs) | These source builds predate the Debian migration |
| **Debian 13 ARM64** | Quickstart, MTP/VSTest and standalone runtime app | Linux ARM64 release used in remote builds | Same-guest HTTP recovery, [downloaded SDK RBE](#macos-client-with-debian-arm64-workers) | [Native runtime 10.0.16 and 11.0.1](#standalone-coreclr-with-bazel) and [full and split VMR SDK 11.0.101](#net-11-vmr-on-linux-arm64) | Clang 22.1.8. Cross-host recovery and source-build RBE remain unqualified |
| **Ubuntu 26.04 x64** | Qualified (downloaded SDK quickstart; native x64 controls on 9.3.2) | Qualified (`native-v0.1.1`) | RBE & cross-VM recovery (NativeLink) | Historical SDK 10 / runtime 10.0.0 controls (Bazel 9.3.2); not a launch blocker | Whole upstream graphs, component SDK, and .NET 11 source builds unqualified |
| **Windows x64** (Server 2025) | In progress (**21/22** graph slices, 12/12 MTP/VSTest, downloaded WPF/WinForms, WinForms/WPF/combined source-pack apps) | Qualified (`native-v0.1.1`; requires VC++ redistributable) | Loopback RBE (Buildbarn) | Experimental WinForms/WPF source graphs & packs (91-project WPF runtime graph) | Bash fallback apostrophe bug; no filesystem isolation; Session 0 WinForms Primitives & WPF PresentationCore suite failures; `VisualBrush` crash with MSVC 14.52.37032; cross-host recovery/sharding/coverage unqualified |
| **Windows ARM64** (Win 11 Pro) | In progress (**21/22** graph slices, 12/12 MTP/VSTest, quickstart) | Unqualified (fallback) | Unqualified | Unqualified | Same Bash fallback apostrophe bug; desktop & native helpers unqualified |

## Releases and native AOT tools

<a id="native-aot-tools"></a>

- **Bundle checks.** On Debian 13 ARM64, `bazelisk test //tests/suites:release_bundle_test //tests/suites:native_tools_bundle_test` verified every archive member against declared inputs, including modes, ownership and timestamps. With Bazel 9.4.0 and SDK 11.0.101, the source, registry and native archives and checksum files matched the Python baseline byte for byte. The native test needs a host linker and Native AOT packages. No release was published.
- **Source release 0.1.0:** On macOS ARM64 the packaged `.bcr/smoke` module built `//:layout`, the public API targets and `@rules_msbuild//:init` through a temporary registry pointing to the local source archive. Both archive checksums passed and the layout matched its input byte for byte. The public release URL was outside this check. See [release preparation](../CONTRIBUTING.md#source-releases).
- **Native AOT helpers ([native-v0.1.1](https://github.com/keegan-caruso/msbuild-bazel/releases/tag/native-v0.1.1)):** Verified SHA-256 archives for `osx-arm64`, `linux-arm64`, `linux-x64`, and `win-x64`. Passed quickstart byte parity against the managed baseline (22 assembly paths on POSIX, 12 on Windows) with direct `BuildLauncher` and `ArtifactTools` actions. On Windows Server 2025 x64 (requires Microsoft Visual C++ x64 Redistributable, tested 14.44+), both MTP and VSTest passed 6/6 controls each with `BAZEL_SH` missing (see [the current standalone adapter check](../CONTRIBUTING.md#standalone-tools)).
- **Local Native AOT build on macOS ARM64.** `bash scripts/check-native-tools.sh /tmp/new-aot-check` ran the Bazel toolchain checks, verified the packaged binaries and license files, and matched the managed quickstart byte for byte across 22 assembly paths. Use a fresh directory outside Git.
- **Cross-platform launchers.** On macOS ARM64 with Bazel 9.4.0, `bazelisk test //tests/analysis:native_launcher //tests/suites:starlark_lint --lockfile_mode=error --jobs=1 --local_test_jobs=1 --nocache_test_results` checked [launcher selection](api.md#native-aot-tools) for a synthetic Linux ARM64 worker and macOS and Windows ARM64/x64 targets. Init, Explain, MTP and SDK VSTest selected target runfiles. The Windows copy action used the worker tool. Analysis rejected a POSIX Bash path for a Windows launcher and mismatched worker and target SDK versions. These checks did not execute the target binaries or use a remote executor.
- **Windows x64 launcher limits.** On Windows Server 2025 with Bazel 9.4.0 and SDK 11.0.101, the quickstart tests used an explicit `win-x64` SDK selection. With `native-v0.1.1`, `bazelisk run //:app` and `bazelisk test //:tests` passed. Init failed with `Unexpected synchronization mode`. Running either executable directly without `RULES_MSBUILD_LAUNCH_REQUEST` failed with both copies and NTFS symlinks. A local unified ArtifactTools build passed Init, Sync verification, run, test and both direct invocations. That control used a toolchain override. The default release is unchanged.
- **Limits:** Windows ARM64 native helpers and cross-host binary reproducibility are unqualified.

## Bazel test suites

Automatic GitHub CI runs only `//tests/suites:fast_unit_tests` on PRs and pushes to `main`. See [CONTRIBUTING.md](../CONTRIBUTING.md#focused-bazel-tests) for commands.

| Suite under `//tests/suites` | Coverage |
| --- | --- |
| `fast_unit_tests` | 9 managed test classes including package extraction (automatic CI) |
| `unit_tests` | 27 xUnit classes covering sync, graph execution, artifacts, shell scripts and tooling |
| `dotnet_checks` | `-warnaserror` Release build and `dotnet format` verification for the managed tools |
| `repo_checks` | Managed tools, Starlark and shell checks, release archive, SDK host, toolchain pins, unit and contributor tests |
| `graph_controls` | Direct graph and evaluation checks in the shared xUnit assembly, including `graph_sync` and `graph_measurements` |
| `acceptance` | Ten direct graph classes, bound task and native generator replay, executable and protocol tests, quickstart and package SDKs |
| `portable_tooling` | Graph fixture, desktop qualification and runtime preparation checks |
| `contributor_tests` | Application probes, source SDK, host tooling, benchmarks and SDK contracts |

On Ubuntu 26.04 ARM64, the four manual remote-cache integration producers (`complete_remote`, `traversal_remote`, `notargets_remote`, `sdk_remote`) pass against a loopback HTTP cache.

### Debian 13 ARM64 worker image

The [three worker platforms](api.md#choose-the-sdk-and-application-runtime) share a package lock. The embedded manifest in the native and source tiers identifies the full package set used to derive the images. Use the layer inventory to check what is installed.

| Image in `//containers` | Debian packages | Cumulative MiB | Includes |
| --- | ---: | ---: | --- |
| `managed_graph_worker` | 24 | 77.95 | .NET shared libraries, certificates, time zones and Bash |
| `native_runtime_worker` | 161 | 611.17 | Clang, LLD, CMake, Ninja and Python |
| `source_build_worker` | 190 | 748.03 | VMR build dependencies, signature verification and LLDB |
| `apple_container_dev` | 191 | 755.02 | libarchive tools and Bazelisk |

Sizes sum the OCI layer descriptors. Two fresh output bases on macOS ARM64 with Bazel 9.4.0 produced the same developer archive. The lock pins 177 packages from the September 1, 2026 Debian snapshot and 14 from the [LLVM trixie repository](https://apt.llvm.org/trixie/). Filtering kept all 169 copyright notices. CoreCLR requires Python. VMR preparation checks for curl even offline, and patching source-build assets requires Git, which pulls in Perl.

On the same platform, `bazelisk build //containers:{managed,native,source}_configuration --lockfile_mode=error` produced three `rules_pkg` layers. All 33 entries matched the [previous generator](https://github.com/keegan-caruso/msbuild-bazel/blob/d7a813f3/containers/shim.py) by path, type, content, link target, mode, ownership and timestamp. The tar bytes changed. A fresh output base with disk and remote caches disabled reproduced each new layer byte for byte.

```sh
bazelisk build //containers:apple_container_dev_tar --jobs=2 --lockfile_mode=error
bazelisk test //tests/integration:execution_requirements //tests/analysis:deferred_commands_vmr
```

The nested analysis test rejected generic Linux ARM64 for both source producers and the native-only tier for SDK compilation. It checked the selected platform, lock digest and network restriction.

In a local ARM64 managed guest with verified SDK 11.0.101 mounted read-only, `dotnet exec` ran the declared SDK’s MSBuild engine and bootstrapped ArtifactTools and GraphBuild. `dotnet ArtifactTools.dll graph request.json` restored and built one project and the application ran without coreutils. This direct invocation did not exercise a remote executor.

On the native tier, [build each runtime](#standalone-coreclr-with-bazel) with `--@rules_msbuild//msbuild:native_helpers=false` and no action cache. Each ran eight sandboxed actions. All 16 products per version matched the earlier SHA-256s and modes. Bazelisk was supplied separately for both producer tiers.

On the source tier, `bazelisk build @dotnet//:prepare --@rules_msbuild//msbuild:native_helpers=false --spawn_strategy=linux-sandbox` in `examples/source-sdk-app` built ArtifactTools with SDK 10.0.405, verified the VMR signature and prepared offline inputs. Restore needs a writable directory for its migration mutex. The bootstrap points `XDG_RUNTIME_DIR` at the action’s scratch directory relative to the project.

For local builds, [start the developer image](../CONTRIBUTING.md#linux-on-apple-silicon) and run `bazelisk run @dotnet//:doctor` from `examples/source-sdk-app`. A separate [SOS build](../tests/source_sdk/LINUX_ARM64_11.md#check-sos-with-lldb-22) from the pinned VMR produced both native libraries. LLDB 22 loaded the plugin and registered the `sos` command. This check excludes live debugging and dump analysis.

### Contributor bootstrap on macOS and Ubuntu ARM64

On macOS ARM64 with Bazelisk 1.31.0, Bazel 9.4.0 and SDK 11.0.101, 400 targets passed with the module lock enforced. Bazel executed all 400 tests without reusing test results. A separate run of `//tests/suites:{unit_tests,acceptance}` and `//tests/integration:{graph_executable_smoke,package_sdks}` passed all 46 targets with `--//msbuild:native_helpers=false` on the outer build. Nested consumers select helpers independently. Coverage included the local Native AOT bundle, grouped recovery, partition and shared Restore, MTP/VSTest coverage, SDK repository selection and source producer contracts. Cross-platform launcher tests use synthetic targets. This run did not execute Windows binaries or use remote execution.

```sh
bazelisk test //tests/suites:{repo_checks,acceptance,native_tools_bundle_test,graph_sandbox_inputs} \
    //tests/analysis:all //tests/integration:{execution_requirements,sdk_repository,quickstart} \
    //tests/integration:{group_recovery,graph_independent_restore,group_restore,project_groups,source_sdk} \
    //tests/integration:{graph_partitions,graph_coverage,graph_shared_restore} \
    //tests/integration:{package_sdks,init,generated_package,group_sdk_change,graph_executable_smoke} \
    --lockfile_mode=error --jobs=2 --local_test_jobs=1 --test_output=errors --keep_going
```

On macOS ARM64 and Ubuntu 26.04.1 ARM64, `bazelisk test //tests/suites:direct_graphs //tests/integration:graph_independent_restore --jobs=2 --local_test_jobs=1` checked design-time references, launcher behavior, 32-project static Restore and disjoint project folders. A partition with a generated C# mapping matched the whole graph output. The nested `execution_requirements` test still reads `aquery` because Bazel 9.4.0 does not expose action execution requirements to Starlark analysis tests.

At [the earlier graph implementation](https://github.com/keegan-caruso/msbuild-bazel/tree/e798193b) on Ubuntu 26.04.1 ARM64, `bazelisk test //tests/suites:{graph_sandbox,graph_paths,evaluation_transfer,evaluation_reuse,managed_NativePackages} --jobs=2 --local_test_jobs=1` passed all five targets under Bazel 9.4.0. These are direct probes in a disposable guest. They do not qualify full source builds or Linux x64.

In the same Ubuntu guest image, `bazelisk test //tests/integration:{graph_stable,dynamic_sources,compiler_inputs,package_copies,il_sdk,package_sdks} --jobs=2 --local_test_jobs=1` passed all six consolidated scenarios. They cover stable Build and Publish, recursive sources, resolved inputs and prepared Restore. This local run did not use a remote cache.

See [standalone tools](../CONTRIBUTING.md#standalone-tools) and [Starlark tools](../CONTRIBUTING.md#checks) for setup. The Ubuntu image results below use the previous pins.

On Apple silicon, `bash scripts/build-apple-container-image.sh` staged the verified Linux SDK and Bazelisk archives. Both the image build and the guest reported Bazel 9.3.3. In that Ubuntu 26.04 ARM64 image, `bash scripts/run-apple-container.sh bazelisk test //tests/suites:fast_unit_tests --jobs=2 --local_test_jobs=1` passed all 10 fast tests with the [prebuilt image settings](../CONTRIBUTING.md#linux-on-apple-silicon).

A fresh Ubuntu guest with only Bazelisk staged resolved the SDK through `//tests/suites:dotnet` and passed the [former runtime host tests](https://github.com/keegan-caruso/msbuild-bazel/blob/18c1366c/tests/host_tooling/test_source_runtime.py). The prebuilt guest also passed the runtime demo, JIT handoff and desktop launcher checks. See [current runtime preparation checks](#sdk-and-runtime-preparation-checks) for source builds.

With Bazel 9.4.0 and SDK 11.0.101 on macOS ARM64, `bazelisk test //tests/analysis:all //tests/suites:starlark_lint //tests/integration:{execution_requirements,nuget_hierarchy,project_groups,source_sdk} --jobs=2 --local_test_jobs=1` passed. Analysis checked that graph settings ignore the former `--action_env` overrides and artifact actions use `C.UTF-8` and UTC. The nested tests covered NuGet XML suppression and grouped preparation locally.

### Regression coverage on macOS ARM64

Bazel 9.3.3 and SDK 11.0.100 passed 233 repository, analysis and direct graph targets on macOS ARM64. The final run executed 46 targets and reused 187 cached results. The direct fixtures run without Python. Portable tooling and contributor suites still use Bazel-managed Python.

```sh
bazelisk test //tests/suites:repo_checks //tests/analysis:all \
    //tests/suites:graph_controls --jobs=4 --local_test_jobs=4 --test_output=errors --keep_going
```

The producer and consumer checks cover reference selection, stale schemas and missing DLLs. Fresh outputs matched raw MSBuild for mixed frameworks and for source, resource, metadata and property edits. The partition calibration command and its predecessor produced equivalent JSON on four synthetic runs. These local checks do not verify remote cache reuse.

The following scenarios passed across three runs in disposable consumer workspaces. The command uses the current direct target for design-time checks. The generated-package check used the pinned .NET 11 SDK, verified a producer edit and rejected missing output, incorrect identity and a source archive. The Linux ARM64 prepared package SDK and Arcade workflows were outside this run. The design-time check resolves staged references and edited sources without compiling the incomplete app. The package-lock case verifies that sync rejects an incomplete dependency closure even when an ambient feed contains the missing package.

```sh
bazelisk test //tests/integration:{execution_requirements,sdk_repository,quickstart} \
    //tests/suites:design_time //tests/integration:{external_projects,generated_package,package_locks,package_sdks} \
    --test_output=errors --keep_going
```

The managed checks cover conditional inner-framework package discovery, Starlark escaping, linked inputs, malformed NuGet metadata, rollback, cancellation and desktop input validation. Desktop tests use SDK MSBuild on macOS. They do not qualify Windows path behavior or the .NET Framework host.

The Unix discovery test verifies that a child holding inherited pipes is terminated after its parent exits. Cleanup after parent exit on Windows remains best effort.

## Core workflows and validation

### Application shortcut and sync diagnostics

**[Build-time contracts](api.md#build-time-contracts).** On macOS ARM64 with Bazel 9.3.3, `bazelisk test //:all` passed in clean copies of quickstart and catalog-web. A second quickstart workspace with a fresh output base reused both `MSBuildSyncPrepare` and `MSBuildGraph` from a shared local disk cache and reran the test. The JSON contracts matched the files at `fc120180` byte for byte, including source-sdk-app tested with a downloaded SDK. This check did not build the SDK from source or test remote cache recovery.

**Compile membership.** On macOS ARM64 with Bazel 9.3.3 and SDK 11.0.100, a disposable quickstart ran `bazelisk run //:app --jobs=1 --disk_cache= --remote_cache= --execution_log_json_file=/tmp/quickstart-actions.json` after each edit. A body edit ran zero Sync actions and one Build, and the app printed the edited message. Adding and removing a C# file each ran one Sync and one Build and changed only the library's declared inputs. The no-op ran neither action. The initial contract matched ordinary evaluation byte for byte. Sync rejected a custom source-reading target, an implicit import and an orphan C# file. Quickstart performs Restore inside each fresh Build.

**[Scoped Restore](api.md#scoped-project-groups).** The macOS ARM64 `//tests/integration:project_groups` and `//tests/integration:group_restore` checks used Bazel 9.3.3 and SDK 11.0.100. A C# body edit changed the built DLL with zero Sync or Restore actions. Editing a project lock or changing a package pin ran Restore only for the dependent closure. Editing a shared import reran both consumers. Selected NuGet targets, libraries and dependency groups matched clean offline Restore. Package path exposure fell back to in-action Restore, and the graph rejected a mismatched package lock.

Verified on macOS ARM64 (`//tests/integration:{init,init_tests,quickstart,source_sdk}`, `//tests/suites:managed_SyncContracts`, `//tests/suites:managed_NuGetUpdate`):

- **`msbuild_app` / `msbuild_workspace`:** Single- and multi-app discovery, `.slnx` selection, Publish/library layouts, reviewed `compileGlobs`, and `--check` drift diagnostics.
- **Initialization & updates (`init`, `update`, `upgrade`):** Auto-detects C#/F#/VB projects, VSTest (xUnit 2, NUnit 4, MSTest 3) and MTP (`xunit.v3.mtp-v2`), centrally versioned NuGet packages (with root `NuGet.Config`, preserving case-insensitive spelling), `--mappings` attestation, and `//:upgrade -- --sdk 11.0.101`.
- **Diagnostics** — `//:explain` compares JSON execution logs across edits. On macOS ARM64, `bazelisk test //tests/integration:init` verified an `MSBuildGraph` span in the Bazel trace and a nonempty compact execution log.
- **Limits:** Package initialization has only been qualified on macOS ARM64 with public HTTPS V3 feeds; `upgrade` covers downloaded SDKs with `rollForward: disable`.

**[Isolated reference inference](api.md#reference-inference).** On macOS ARM64 with downloaded SDK 11.0.100, `QualificationContracts.IsolatedLockedReferenceInferenceMatchesQualificationBuild` ran prepared Sync and GraphBuild on a single locked C# app. The package supplied distinct compiler and runtime DLLs. The SDK reference list, generated JSON and Starlark, and all application output hashes matched the full qualification control. Inferred Sync reported zero compiler tasks versus one in the control. Both apps ran, and the inferred preparation rejected a property function in the shared props file. This covers an isolated framework-dependent app and a local managed package feed.

### Bazel-only graph validation

Unsplit graph binaries and layouts share a manifest that always lists the selected entry assembly. On macOS ARM64, the released `native-v0.1.1` helper (`ArtifactTools layout request.json @manifest`) copied an entry DLL and a nested resource byte for byte and rejected a missing DLL. This direct check excludes Bazel tree expansion. Run `bazelisk test //tests/integration:graph_consumer //tests/integration:graph_executable_smoke` to exercise graph selection and launch.

On macOS ARM64 with Bazel 9.4.0 and SDK 11.0.101, `bazelisk test //tests/analysis:all //tests/integration:execution_requirements //tests/integration:graph_independent_restore --jobs=2 --local_test_jobs=1` verified staged partition builds by default. The independent Restore test compared the staged output and the [local sandbox opt-in](api.md#direct-sandbox-inputs) with the whole graph, including a generated C# input. This check ran locally.

- **[Scoped project groups](api.md#scoped-project-groups)** — On macOS ARM64 with Bazel 9.3.3 and SDK 11.0.100, `bazelisk test //tests/integration:project_groups --jobs=1` matched the root contract with whole-graph Sync before and after a shared import edit. A single selector ran one preparation action. Adding a dependency reran the new group and its two consumers. An unrelated group left all contracts cached. Compile membership mode reused all four contracts for a body edit and reran the owning group and its consumer for a new file. Controls rejected undeclared edges and imports, changed global properties, output mismatches and cycles. The fixture covers package-free evaluation and local cache reuse.
- **Locked group qualification** — On the same host and pins, `bazelisk test //tests/integration:group_qualification --jobs=1` inferred references for a Newtonsoft.Json library and its app with zero compiler calls. The full app control compiled twice. An analyzer consumer compiled its three-project closure and strict inference rejected it. Compiler and copy selections and Build output paths, hashes, and modes matched full qualification, including a Build that consumed the app group's portable Restore. An analyzer body edit reran qualification for its consumer and changed the runtime output. An app lock edit reran only the app. Building a new independent group reused the existing group actions. Edits to the shared mappings and package inventory reran their consumers. Under a shared inventory, a package-free branch and its leaf inferred references with zero compilers, and the branch qualified for portable Restore. Strict inference rejected the leaf after its native lock was removed. The test uses the local Bazel action cache.

- **[Split group builds](api.md#compile-and-run-groups)** — On macOS ARM64 with Bazel 9.3.3 and SDK 11.0.100, `bazelisk test //tests/integration:{group_builds,locked_group_builds} --jobs=1` matched fresh whole-graph runtime paths, hashes and file modes for an SDK C# diamond. The package-free no-op compiled nothing. A private leaf edit preserved its reference DLL, rebuilt only the leaf, and refreshed the runtime DLL. A public leaf API edit rebuilt all four projects. A conditional edge omitted the inactive library from the runtime layout. The locked fixture switched between two local package versions, used portable Restore and matched the whole-graph layout. With transitive compiler references disabled, both portable and in-action Restore matched the whole-graph runtime layout. A private leaf edit again rebuilt only the leaf.

- **Selected layout staging** — With SDK 11.0.100 on macOS ARM64, the standalone managed runner (`-class GraphPackagingOutputs -class GraphSandboxInputs`) passed 27 tests. When layouts are omitted, exact owned files outside retained product trees move directly to their declared file exports. Mixed selected and omitted layouts preserved runtime data, legitimate empty directories and executable modes. Missing files and symlinks failed publication. Full-layout publication retains its existing path. This control does not measure Bazel output scanning or cache recovery.

- **Selected path exports** — On the same host and pins, `bazelisk test //tests/analysis:all //tests/integration:group_builds //tests/suites:starlark_lint --jobs=2 --local_test_jobs=1` passed. A mixed App/Extra Build retained only App and matched metadata, exact-file and active copy exports while rejecting inactive copies, omitted layouts and workspace-only paths. An independent synthetic-provider ArtifactTools smoke checked nested file/directory exports, merged subtrees and differing SDK-copy bytes. Copied Content remains outside inferred group reference-boundary eligibility.

- On the same host and pins, `bazelisk test //tests/integration:group_recovery --jobs=1` matched whole-graph runtime layouts with selected publication after source additions and removals, project additions, and shared import edits. The no-op executed zero actions. Source membership changes rebuilt the owning group and its consumer. Adding an independent project compiled only that project. Adding a referenced project compiled it and its new consumer. A fresh Bazel output base recovered all actions from a read-only loopback HTTP cache, including six Sync and six Build actions. Selected runtime layouts and declared output files preserved paths, SHA-256 values and modes across recovery.

- On macOS ARM64 with Bazel 9.3.3, `bazelisk test //tests/integration:group_sdk_change --jobs=1` switched the downloaded SDK from 11.0.100 to 10.0.302 while keeping the C# library and its `netstandard2.1` target fixed. The scoped split Build and the fresh whole-graph control each compiled the library once per SDK and matched its layout paths, SHA-256 and modes. The fixture declares the locked .NET Standard targeting pack and performs offline Restore inside Build.

- **Shared group sources** — On the same host and pins, `bazelisk test //tests/integration:shared_group_sources --jobs=1` linked one C# file into the app and a library in separate groups. The initial build and body edit matched the whole-graph runtime layout. The body edit recompiled only the two projects that use the file.

- **Group sandbox inputs** — On the same host and pins, `bazelisk test //tests/suites:graph_sandbox_inputs --jobs=1` verified that input validation accepts unused assembly metadata for a declared external group dependency. The runner still rejects invalid paths, unknown bindings, duplicates and missing required artifacts.

- **Analysis on macOS ARM64** — `bazelisk test //tests/analysis:all` passed with Bazel 9.3.3. Independent partitions keep glob-only sources out of Restore and export declared products without a workspace tree. Cross-target diagnostics select the managed runner when the native helper CPU differs. These checks inspect actions and runfiles without executing the target binaries.
- **macOS ARM64:** With SDK 11.0.100, `bazelisk test //tests/integration:graph_executable_smoke //tests/suites:graph_executable_launcher //tests/integration:graph_protocols` passed the selected runtime, launcher, MTP and VSTest controls. Five standalone xUnit tests in `GraphSync` and `GraphMeasurements` passed, including the two inner framework builds and outer coordinator. The [worker and replay commands](../CONTRIBUTING.md#standalone-tools) matched all 55 outputs of a three-project body edit. The replay driver rejected both parent traversal and an output through a symlink.
- **macOS ARM64 graph scenarios** — The six [partition and Restore tests](../CONTRIBUTING.md#integration-tests) passed with Bazel 9.3.3. With a primed reference package cache, `bazelisk test //tests/suites:graph_framework` reproduced the same net462 library twice and rejected an unowned reference.
- **HTTP recovery on Debian 13 ARM64** — With Bazel 9.4.0 and SDK 11.0.101, the [managed probe](../tests/graph_build/Cache/Quick.cs) stopped the producer and ran the app and forced test in a fresh output base. Both sync and graph hit the read-only loopback cache. All 46 declared entries matched, with 7 AC reads, 197 CAS reads and zero writes. Run `bash scripts/managed.sh tests/graph_build/Cache/Cache.csproj linux NEW_DIR --rules "$PWD" --expected-revision "$(git rev-parse HEAD)" --bazel "$(command -v bazelisk)"` from a clean checkout. A third output base reused Sync, rebuilt the edited library, printed the new greeting and independently bootstrapped `GraphBuild.dll` with the same SHA-256. Neither consumer uploaded data.
- **Sharding and Coverlet coverage** — On macOS ARM64, `bazelisk test //tests/integration:graph_coverage` passed three-shard MTP (`coverlet.MTP` 10.1.1) and VSTest (`coverlet.collector` 6.0.4) runs with LCOV merging and test-cache reuse. Linux, Windows, F# and directory-source coverage/sharding remain unqualified.

<a id="source-runtime-product-on-arm64"></a>
- The [older Ubuntu ARM64 fixture](https://github.com/keegan-caruso/msbuild-bazel/blob/e798193b/docs/support.md#source-runtime-product-on-arm64) hid the SDK in a separate filesystem namespace. The Debian runtime fixture checks loaded files and empty `--list-sdks` output in a clean process environment. It does not prove filesystem isolation.

## Source toolchains and NativeAOT

The standalone native runtime and the VMR SDK target the [Debian 13 ARM64 worker](#debian-13-arm64-worker-image) with Clang 22.1.8. Allow four CPUs, 12 GiB of RAM and 60 GiB of free space for a fresh SDK build. These builds produce unsigned developer outputs. Signing and upstream test-suite parity remain unqualified.

### SDK and runtime preparation checks

**Native toolchains.** Use a [declared compiler tree or pinned sysroot](api.md#native-toolchain-archives). The [previous package assembler](https://github.com/keegan-caruso/msbuild-bazel/blob/d7a813f3/docs/support.md#sdk-and-runtime-preparation-checks) and its archive output group were retired. On macOS ARM64 with Bazel 9.4.0, `bazelisk test //tests/analysis:native_tree_binding --lockfile_mode=error` verified the tree, path and declared inputs. Run `//tests/integration:runtime_repository` to check the sysroot archive. On Linux ARM64, `//tests/integration:native_preparation` checks the versioned native sources, including the relative link, executable mode, edits and read-only HTTP cache recovery.

**SDK and runtime layouts.** The [managed commands](../tools/ArtifactTools/SourceLayouts.cs) use the producer's bootstrap SDK when composing the compiler itself. The archive benchmark declares a separate downloaded SDK 11.0.101 for this step. Run `bazelisk test //tests/suites:source_sdk_tests //tests/analysis:all --build_tests_only` for archive, inventory, link, overlay and declaration checks.

On Debian 13 ARM64 with Bazel 9.4.0, a generated `--sdk-zstd` workspace reused the source-built 11.0.101 installer as `//:sdk`. Building `//:sdk_zstd //:sdk_zstd_provenance //:layout_zstd //:layout` reproduced the Python 3.15.2 compressor’s 321,674,970 bytes exactly. Gzip and zstd extracted identical files. With the smoke app bound to the zstd layout, a source edit changed the assembly. A fresh output base recovered compression, extraction and the edited graph from disk cache and reran the app on 11.0.1. This check reused an installer and a local cache. It did not rebuild the SDK or exercise remote execution.

**Runtime 10.0.16 from source.** The [setup and demo commands](../tests/runtime/README.md) use the pinned SDK. On Debian 13 ARM64 in Apple Container (4 CPUs, 12 GiB), run `bash scripts/setup-source-runtime.sh OUTPUT` with a fresh directory, then repeat with `--resume` and `--test`. For cache recovery, supply `--cache-url` on the first run. The worker uses Clang 22. Linux mappings enable `DeterministicSourcePaths` so ILLink preserves mapped symbol paths. Without it, 108 DLLs and 18 PDBs differed between staging directories.

At [the comparison revision](https://github.com/keegan-caruso/msbuild-bazel/tree/51f705cc), Bazel 9.4.0 and SDK 11.0.101 built the unsigned IL product from [the pinned source](../examples/source-runtime-app/source.json). Managed `native-inputs SOURCE OUTPUT arm64` matched the [Python preparation](https://github.com/keegan-caruso/msbuild-bazel/blob/51f705cc/scripts/source_runtime/native.py) byte for byte. Both builds used the same generated ProjectSync inputs and separate output bases. All 649 layout files matched by path, mode and SHA-256. Both packages hashed to `793d4711909472da98b11d9f4df5d72dd60654f5d942cd5d8774a199ee5304ed`. The app loaded 172 framework members. The [verifier](../tests/graph_build/upstream/verifier/Program.cs) checked the package, runtime-only execution and failure without CoreCLR.

| Control | Observed result |
| --- | --- |
| Edit the `PipeOptions.cs` constructor with unchanged build flags | One managed graph, one runtime layout and one package rebuilt. Only the Pipelines DLL and PDB changed. A fresh edited build without caches matched. Reverting restored the original layout and package. |
| Stop the producer and start another guest on the same Mac | A fresh workspace and output base recovered all 18 build actions with `--experimental_remote_require_cached` and a read-only HTTP cache. No local product builds or uploads. |
| Run `bazelisk test //:app_test //:runtime_test --nocache_test_results` in the consumer | Both tests executed. The package, layout and verifier report matched the producer. The cache served four more action hits, including two XML generation steps. |

These checks cover separate guests on one physical host, selected runtime APIs and the Linux ARM64 strip test. The Apple controller tests simulate container operations. The product checks ran inside the guests.

Run the portable controls with the repository's Bazel and SDK pins.

```bash
bazelisk test //tests/suites:source_sdk_tests //tests/suites:runtime_tests \
  //tests/suites:cache_recovery
```

The [SDK driver](../tests/source_sdk/README.md), [runtime preparation and measurement tools](../tests/runtime/README.md) and [graph qualification commands](../tests/graph_build/upstream/README.md) use SDK 11.0.101. Bazel builds their self-tests with the declared SDK. For standalone runs, `scripts/managed.sh` uses `RULES_MSBUILD_DOTNET_ROOT` or asks Bazelisk for the pinned SDK. Selected fixtures and the default Apple image import still use Python. The [optional zstd handoff](../tests/source_sdk/LINUX_ARM64_11.md#smaller-transfers) uses the declared zstd 1.5.7 CLI.

For the prior Ubuntu package catalogs and archive-based native inputs, use the [historical preparation instructions](https://github.com/keegan-caruso/msbuild-bazel/blob/e798193b/docs/support.md#sdk-and-runtime-preparation-checks).

### .NET 11 VMR on Linux ARM64

The [11.0.101 source pin](../msbuild/source_sdk/pin-linux-arm64-11.json) uses signed VMR `d203efbc` and bootstrap SDK 11.0.100. The ArtifactTools controller uses SDK 10.0.405 and runtime 10.0.16. The [standalone producer](../msbuild/source_runtime/11.0.1/source.json) uses runtime `ee358105` and ASP.NET Core `eaa350d1`. See [release inputs and preparation](../tests/source_sdk/LINUX_ARM64_11.md).

On Debian 13 ARM64 with Clang 22.1.8 and Bazel 9.4.0, `bazelisk test //:tests --jobs=1 --lockfile_mode=off --disk_cache= --remote_cache= --spawn_strategy=linux-sandbox` in [source-sdk-app](../examples/source-sdk-app/README.md) passed with the full SDK. The shell worker ran the offline VMR build after signature verification and bootstrap preparation. All ten sandboxed actions ran without cache hits. This run excludes split builds and remote recovery.

Before the switch to the shell worker, the [Debian 13 ARM64 worker](#debian-13-arm64-worker-image) built the full and split SDKs in `linux-sandbox` with Bazel 9.4.0 and Clang 22.1.8. The installer reports SDK 11.0.101, both shared frameworks at 11.0.1 and RID `debian.13-arm64`. From [source-sdk-app](../examples/source-sdk-app/README.md), use a fresh absolute `base` and execution log for each run.

```bash
bazelisk --batch --ignore_all_rc_files --output_base="$base" build @dotnet//:layout \
    --output_groups=+profile,+modes --jobs=1 --lockfile_mode=off --disk_cache= \
    --spawn_strategy=linux-sandbox --remote_download_outputs=all \
    --remote_cache="$url" --remote_cache_async=false --remote_timeout=600s \
    --noremote_accept_cached --execution_log_json_file="$log"
```

Use a private loopback cache for the producer. Switch it to read-only and replace `--noremote_accept_cached` with `--noremote_upload_local_results --experimental_remote_require_cached` for recovery. For the independent build, use a fresh output base with `--remote_cache=` and omit the upload and download options. To repeat with the split producer, set [`components = True, split_fsharp = True`](api.md#cache-sdk-components-separately) in the module.

The full and split layouts matched across all 5,832 installer entries (4,900 files, 600 directories, 332 links) and the separate mode manifest. The comparison checked paths, file SHA-256s, modes and link targets. The split build matched all 500 component files including the stage reports. The HTTP checks used the three-column mode manifest before the archive action began recording file types.

The updated producer repeated both builds independently without an action cache on the same image. All 5,832 installer entries, 500 component files and the per-mode reports matched. The original path, mode and link columns matched byte for byte. The new fourth column matched each entry’s type. The read-only hit counts below apply to the earlier producer.

| Producer | Read-only HTTP hits | Successful GETs | Writes |
| --- | ---: | ---: | ---: |
| Full SDK | 4/4 | 4,930 | 0 |
| Split SDK with separate F# | 7/7 | 5,439 | 0 |

Each recovery used a fresh output base in the producer’s guest. Both recovered all 5,233 declared file outputs including `sdk.modes`. On the earlier [Debian worker at 3a96e388](https://github.com/keegan-caruso/msbuild-bazel/tree/3a96e388), both SDKs passed the [consumer scenarios](../tests/source_sdk/README.md) for Pack, package consumption and edit, Razor rendering and Publish/run. Consumer actions could run locally on cache misses.

In [standalone-runtime-11](../examples/standalone-runtime-11/README.md), `bazelisk build @dotnet//:sync --output_groups=projection_inventory --jobs=2` verified the projected input inventory for 702 project configurations. The 344 regenerated project locks reproduced the Linux restore bytes and the ASP.NET Core manifest matched all 132 projects. Full Sync was interrupted after the 6 GiB guest recorded an out-of-memory kill during compiler qualification. Use the 12 GiB setup below for the full run.

**Earlier Ubuntu results for SDK 11.0.100**

- **Direct VMR SDK (`dotnet.source_sdk`):** Built SDK 11.0.100 + Core/ASP.NET 11.0.0 from signed VMR `297acf93` directly into `@dotnet//:layout` without an archive step; optional `@dotnet//:archive` matches layout paths, modes, and symlinks. The [consumer scenarios](../tests/source_sdk/README.md) passed Pack, package consumption, Razor rendering, and Publish/run. `@dotnet//:doctor` checks prerequisites and disk usage without building the VMR.
- **<a id="component-sdk-qualification"></a>Component SDK (`components = True`, optional `split_fsharp = True`):** Passes the same app, edit, sync, archive, and consumer scenario checks as the full VMR build; all 7,560 paths/modes/symlinks and all binary payloads match (only 20 `.deps.json` and 10 `.nupkg` files differ in ZIP timestamps and package SHA-512 metadata).
- **<a id="component-cache-checks"></a>Private HTTP cache checks:** Start a disposable loopback service with `bash scripts/managed.sh tests/graph_build/Cache/Cache.csproj serve --root NEW_DIR --sdk --port 0`. Add `--socket NEW_SOCKET` for a Unix relay. Write `consumer` to `NEW_DIR/phase` and wait for `metrics.json` to confirm the switch before starting a read-only consumer. Check the SDK metadata with `tests/source_sdk/verify-recovery.jq`.

For a fail-fast consumer use `bash scripts/managed.sh tests/graph_build/Cache/Cache.csproj guard --cache URL --report NEW_JSON -- bazelisk --batch --output_base=FRESH build TARGET`. The POSIX guard stops its process group on a miss and records HTTP 502 for transport failures. On Debian 13 ARM64, `bazelisk test //tests/integration:group_recovery //tests/integration:native_preparation` recovered all 23 grouped actions and both native actions from the shared implementation with zero consumer writes.

### F# and Visual Basic consumers

On Debian 13 ARM64, the [managed `vb` and `fsharp` checks](../tests/source_sdk/README.md) recovered both the full and split SDK 11.0.101 builds from read-only HTTP, executed edited apps and recovered each graph in a fresh output base from disk cache. The SDK pins FSharp.Core 11.0.102. Reversing the F# signature and implementation files produced the expected FS0238 error. Automatic compiler-reference qualification and `compileGlobs` remain C# only. The compact C# toolchain omits F#.

### Standalone CoreCLR with Bazel

Runtime layouts use Bazel-written dependency, runtime configuration and version files. The in-tree managed layout helper hashes the declared graph contract at execution so `graphContractSha256` also covers generated contracts. On macOS ARM64 with SDK 11.0.101, `bash scripts/test-managed.sh -class RuntimeLayouts` checked changed contract bytes, conflicting outputs and escaping receipt paths. Run `bazelisk test //tests/integration:graph_layouts` for the three-project CoreCLR and ASP.NET Core metadata fixture. These checks omit native compilation.

On macOS ARM64 with SDK 11.0.101, `bash scripts/managed.sh tests/runtime/Preparation/Preparation.csproj self-test` ran the worker script with synthetic runtime, full SDK and staged SDK inputs. It rejected a changed manifest and a shared scratch directory, checked product handoffs and verified cleanup. This control excludes Debian compilation and cache recovery. The independent builds and HTTP recovery checks in the table below predate the shell worker.

On the [Debian 13 ARM64 worker](#debian-13-arm64-worker-image) with Clang 22.1.8 and Bazel 9.4.0, two independent output bases built CoreCLR, libraries and the host in `linux-sandbox`. A third base required read-only HTTP hits. All 16 native files matched by SHA-256 and mode across all three bases for each version. Clang command recording is disabled to keep local paths out of debug information. CoreCLR assembly uses DWARF 4 line tables to avoid checksums of temporary preprocessed sources.

| Native products | Read-only hits | Successful GETs | Writes |
| --- | ---: | ---: | ---: |
| [10.0.16](../examples/source-runtime-app/README.md) | 7/7 | 110 | 0 |
| [11.0.1](../examples/standalone-runtime-11/README.md) | 7/7 | 111 | 0 |

For [runtime 10.0.16](../msbuild/source_runtime/10.0.16/source.json), the [downloaded SDK driver](../tests/runtime/README.md) used SDK 11.0.101 and the .NET and ASP.NET Core 10.0.16 targeting packs. Running `downloaded SOURCE OUTPUT --slice=runtime-product --architecture=arm64 --distdir=DIRECTORY` verified 631 project configurations, 563 compilation nodes and 172 framework producers. The workspace contained 10,063 graph inputs and the traversal lock needed for [lock export](api.md#standalone-coreclr-runtime). The export reproduced the NuGet configuration, package manifest, 320 project locks and output selection byte-for-byte.

On Debian 13 ARM64 with Clang 22.1.8 and Bazel 9.4.0, the [11.0.1 standalone example](../examples/standalone-runtime-11/README.md) passed `bazelisk test //:smoke @dotnet//:package_test --jobs=1 --lockfile_mode=off --disk_cache= --remote_cache= --spawn_strategy=linux-sandbox --nocache_test_results`. The smoke test loaded 181 managed assemblies. The package test matched those and 16 native binaries to the layout. All 24 sandboxed actions ran without cache hits. The shell worker built CoreCLR, libraries and the host. Four bootstrap actions invoked the declared SDK directly. Recovery of 11 app, layout and package actions and archive SHA-256 parity were verified only with Clang 18.1.8.

Run the commands below in either example with a fresh absolute `base` for each step and a private HTTP cache at `url`. For the native checks, run only the `@dotnet//:native_products` command in each step. The additional build and tests exercise the wider 11.0.1 checks.

1. For the independent build, use `cache=(--remote_cache=)` and run only the native build.
2. For the producer, use the cache flags below.
3. For recovery, switch the service to read-only, replace `--noremote_accept_cached` with `--noremote_upload_local_results --experimental_remote_require_cached` and repeat the producer build. For the wider checks, run the tests in this output base without requiring cache hits for test inputs.

```bash
bazel=(bazelisk --batch --ignore_all_rc_files --output_base="$base")
flags=(--jobs=1 --lockfile_mode=off --disk_cache= --spawn_strategy=linux-sandbox
  --extra_toolchains=@@rules_msbuild++dotnet+dotnet_bootstrap//:sdk_registered)
cache=(--remote_cache="$url" --remote_cache_async=false --remote_timeout=300s
  --remote_download_outputs=all --noremote_accept_cached)
"${bazel[@]}" build @dotnet//:native_products "${flags[@]}" "${cache[@]}" \
  --execution_log_json_file="$base/native.json"
"${bazel[@]}" build //:app @dotnet//:layout @dotnet//:runtime_package \
  "${flags[@]}" "${cache[@]}" --execution_log_json_file="$base/product.json"
"${bazel[@]}" test //:smoke @dotnet//:package_test "${flags[@]}" \
  --remote_cache="$url" --noremote_upload_local_results --remote_download_outputs=all \
  --local_test_jobs=1 --nocache_test_results --test_output=all
```

**Earlier Ubuntu ARM64 controls.** Both [projected runtime graphs](design.md#standalone-runtime-graphs) passed Sync, Restore and managed Build on Ubuntu 26.04 ARM64 with Bazel 9.3.3 and SDK 11.0.100. The complete evaluated JSON matched each full-archive control, including configurations, inputs and dependency edges. The projected files matched the prepared sources by SHA-256, and every expected managed assembly matched the control by SHA-256.

| Runtime pin | Project configurations | Build / Restore contract paths | Projected files | Managed assemblies |
| --- | ---: | ---: | ---: | ---: |
| [10.0.0](https://github.com/keegan-caruso/msbuild-bazel/blob/e798193b/msbuild/source_runtime/10.0.0/source.json) | 631 | 10,061 / 856 | 10,915 | 172 |
| 11.0.0 | 702 | 10,715 / 941 | 11,654 | 181 |

Both no-ops recorded zero execution spawns. For each runtime, a fresh output base recovered all seven actions from the same guest's read-only HTTP cache with zero uploads. Repacking the pinned source archive with a single CoreCLR C++ comment reran only projection and hit the cache for the other six actions. Both controls preserved the contract and matched the projected and managed output paths, hashes and modes. The portable `//tests/suites:managed_RuntimeRecipes` suite covers projection and full qualification with synthetic inputs. See [paired timings and reproduction](performance.md#standalone-runtime-managed-graphs).

Both runtime packages at their original pins built with the pinned package controller at `6d008205` on the same Ubuntu ARM64 guest. Each runtime passed forced `//:smoke` and `@dotnet//:package_test` runs. Smoke loaded every managed framework assembly from the source-built runtime. The package tests matched archive paths, hashes and executable bits to the layout and verified SDK-free, unsigned IL products with 172 or 181 managed assemblies and 16 native binaries each. Packaging and tests reused the recovered output base and Bazel server with zero executions of the managed runtime actions. Native compilation and product tests ran on the guest.

- **Earlier cross-host recovery of .NET 11** ([`72e148e0`](https://github.com/keegan-caruso/msbuild-bazel/tree/72e148e031dd28d251837888bacb834cc2c496b9)). A Mac mini ARM64 guest recovered 17 of 18 actions over HTTPS from a MacBook Pro seed. Toolchain extraction ran locally. All 685 files matched hashes and modes, the runtime archive matched by SHA-256, and both guests passed the two forced tests. The read-only consumer made 22,470 successful GETs and zero writes.
- **Developer packs.** Both the downloaded compiler and component SDK publishes selected 176 source-built reference assemblies, the apphost template and 196 self-contained runtime assets. Framework-dependent and self-contained execution passed. [Downloaded compiler](../examples/runtime-packs/README.md) · [Component SDK](../examples/runtime-packs/component/README.md)

### Standalone ASP.NET Core with Bazel

[standalone-aspnet-11](../examples/standalone-aspnet-11/README.md) (`kind = "aspnetcore-standalone"`) builds 101 `dotnet/aspnetcore` + 31 `dotnet/runtime` projects, verifies 132 web assemblies and Kestrel HTTP 200 via `//:smoke`, and exports 824 matching files in `@dotnet//:runtime_package`. Omits ASP.NET analyzers, source generators, and browser assets; Windows EventLog uses throwing stubs on Linux.

## Remote execution and shared cache

### macOS client with Debian ARM64 workers

Bazel 9.4.0 on macOS ARM64 used SDK 11.0.101 and NativeLink 1.9.0 in two separate [Debian ARM64 guests](#debian-13-arm64-worker-image) on the same machine. Configure each executor to match the [worker tier and package lock](api.md#choose-the-sdk-and-application-runtime). Use a short worker directory such as `/w`. The longer temporary path in the NativeLink example exceeded MTP’s Unix socket limit.

```bash
bazelisk test //tests/integration:cross_os_execution \
    --test_env=RULES_MSBUILD_REMOTE_EXECUTOR=grpc://127.0.0.1:55107 \
    --test_env=RULES_MSBUILD_REMOTE_TEST_EXECUTOR=grpc://127.0.0.1:55108 \
    --test_timeout=1200 --nocache_test_results --test_output=errors
```

The [integration test](../tests/integration/scenarios/CrossOsExecution.cs) runs locally and checks each nested spawn for remote execution, zero exit status, a cache miss and the expected platform properties. It uses `--spawn_strategy=remote --noremote_local_fallback --noremote_accept_cached` with the default graph staging and helper settings.

| Executor | Target | Observed result |
| --- | --- | --- |
| `managed_graph_worker` on port 55107 | macOS ARM64 | 75 remote spawns. The app ran before and after an edit. Explain identified the changed file. Sync and its check passed. Grouped builds and partitions using `share_restore` and `cache_restore` matched the whole-graph layouts and ran correctly. |
| `native_runtime_worker` on port 55108 | Linux ARM64 | 40 remote spawns including two Bazel test runners. This tier supplies the shell utilities Bazel’s test setup needs. Omit the second endpoint to skip the Linux-target tests. |

The managed image used `C.UTF-8` and had no coreutils, GNU tar or findutils. A separate quickstart run with native helpers disabled completed seven remote spawns. For Mac targets, the app, Sync, Explain and both test launchers ran on the Mac. Each MTP and VSTest report on both platforms had three passes and one intentional skip. The run excludes x64 workers, native Windows and remote source builds.

### Other execution and cache checks

**Linux path mapping.** On Ubuntu 26.04.1 ARM64 with Bazel 9.4.0, a `run_shell` action marked `supports-path-mapping` recorded `$PWD`, its output argument and the absolute output path. Repeating `bazelisk --batch --output_base=DIR build --strategy=ProbePaths=linux-sandbox --experimental_output_paths=strip //:where` with two fresh output bases gave the same `bazel-out/cfg/bin/where.txt` argument. Both absolute paths still contained the chosen output base. Graph actions use compiler path mapping and [portable Restore outputs](design.md#restore-paths) to handle these differences. This local probe did not test canonical remote execution roots.

**Remote quickstart on Debian 13 ARM64.** The [managed probe](../tests/graph_build/Cache/Remote.cs) ran with Bazel 9.4.0, SDK 11.0.101 and NativeLink 1.9.0. The Linux client and worker ran in separate guests on one Mac. For both managed helpers and a locally built Native AOT helper, all 18 product hashes and modes matched local builds after cold, body and API builds. Only the API edit changed the reference assembly. A fresh guest recovered all six build actions in each mode with uploads disabled and ran the forced test locally.

Run from the same checkout revision on each client. Set `EXECUTOR` to the worker's REAPI endpoint. Transfer the seed receipt to the second client as `$SEED`. For Native AOT, add `--native-tools DIR` with the same Linux `ArtifactTools` binary to both commands.

```sh
bash scripts/managed.sh tests/graph_build/Cache/Cache.csproj remote NEW_DIR --executor "$EXECUTOR" --bazel "$(command -v bazelisk)"
# On a different Linux boot, using NEW_DIR/seed.json from the first client
bash scripts/managed.sh tests/graph_build/Cache/Cache.csproj remote FRESH_DIR --executor "$EXECUTOR" --bazel "$(command -v bazelisk)" --recover "$SEED"
```

The [earlier Python probe](https://github.com/keegan-caruso/msbuild-bazel/blob/55a69e0a3a51d872fca17b530202d2292c92a9e9/tests/graph_build/remote_execution.py) matched all 18 products on Ubuntu 26.04 ARM64 and x64 with five cross-host cache hits. Windows Server 2025 x64 matched all 18 using loopback Buildbarn and WinFsp with native helpers and missing `BAZEL_SH`. The managed command still needs native Windows qualification. Independent Windows hosts, remote Windows MTP/VSTest and Windows recovery remain unqualified.

- **Cross-host quickstart over HTTPS** ([`72e148e0`](https://github.com/keegan-caruso/msbuild-bazel/tree/72e148e031dd28d251837888bacb834cc2c496b9)): A MacBook Pro built all three projects in an Ubuntu 26.04 ARM64 guest with cache reads disabled, then stopped the guest. A fresh Mac mini guest recovered all four build actions (bootstrap, graph and two runtime layouts) from the shared cache. The declared graph workload and all 44 workspace entries matched, including file hashes and modes. The consumer ran the forced test and app with 96 successful GETs and zero writes. This covers the downloaded SDK.

For the [cross-host probe](../tests/graph_build/Cache/Quick.cs), use clean checkouts of the same revision on both Macs. Set `RULES_MSBUILD_SHARED_CACHE_URL` and, for a host relay, `RULES_MSBUILD_SHARED_CACHE_SOCKET`. Run [the Apple Container wrapper](../scripts/run-apple-container.sh) with its defaults (ARM64, 4 CPUs, 6 GiB). The optional Rosetta mode (`RULES_MSBUILD_CONTAINER_ARCH=amd64`) uses libarchive to avoid GNU tar's `openat2` failure and is outside this probe. Inside each guest, run `bash scripts/managed.sh tests/graph_build/Cache/Cache.csproj cross-host PHASE /tmp/probe --rules /workspace --revision FULL_SHA --nonce NONCE` with the same fresh nonce. Use `seed` first and copy `/tmp/probe/report.json` to `/evidence` before the guest exits. Transfer only that report to the second checkout as `artifacts/seed.json`. Use `action` there with `--seed /src/artifacts/seed.json`. Guest relay startup uses Bazelisk to acquire the pinned SDK with cache rc files disabled. A single Debian ARM64 guest exercised both phases of the managed command, matching all 44 workspace entries and the workload digest. Independent-host evidence above applies to the pinned revision.

## Windows qualification in progress

The [quickstart](../examples/quickstart/README.md) includes `win-x64`. On macOS ARM64, Bazel 9.4.0 resolved both Windows x64 toolchains and recorded the SDK 11.0.101 ZIP and SHA-512 integrity value in the lockfile. Run `bazelisk query 'set(@dotnet//:sdk_win_x64 @dotnet//:runtime_win_x64)'` in a copy of the example. The `//tests/integration:quickstart` and `//tests/integration:package_sdks` tests passed on macOS. These checks cover selection without executing the Windows tools.

Tested on **Windows Server 2025 x64** and **Windows 11 Pro ARM64** (Bazel 9.3.3, SDK 11.0.100, commit `21fc239`):

- **Passing:** All 4 tool builds, **21/22** ordinary graph slices, **12/12** real MTP/VSTest protocol cases, physical-runfiles quickstart (`--windows_enable_symlinks --enable_runfiles`), default manifest-runfiles quickstart, short-view path handling, worker-process Sync cleanup, and isolated Windows NuGet machine settings.
- **Blocking gap (full acceptance unqualified):** On native Windows without native helpers, Bazel 9.3.3's generated Bash `.exe` launcher fails before starting the app when an argument contains an apostrophe (`bash_launcher.cc` leaves `'` unescaped).
- **Other limits:** Build and Sync run with caller permissions (former Windows AppContainer isolation was retired); source-built Windows SDKs, cross-host recovery, sharding, and coverage remain unqualified.

## Qualified SDKs

Qualified via native integration suites and standalone probes (SDKs 8/9 unsupported; unknown SDKs/workloads fail):

| SDK / Framework | Qualified scope | Notes / limits |
| --- | --- | --- |
| `.NET` / `Web` / `Razor` / `Worker` | Build, Publish, app/test layouts, compiled Razor, static assets | `//tests/integration:{quickstart,sdk_web,worker_sdk,catalog_web}` |
| `Traversal` / `NoTargets` / `IL` / `Arcade` | Locked package SDKs, Build/Pack/Publish, deterministic IL | `//tests/integration:{traversal,notargets,il_sdk,arcade_sdk}` |
| **Avalonia Desktop 12.2.0** | macOS ARM64 ([`avalonia`](../tests/graph_build/Applications/README.md)): compiled XAML, AppKit window, button clicks, edit rebuild | Requires an active display. Managed rerun compiled but Avalonia.Native returned render-timer error `-6661` before opening a window. |
| **Blazor WebAssembly** | macOS ARM64 ([`blazor-wasm`](../tests/graph_build/Applications/README.md)): 26 locked archives, headless Chrome Wasm counter & Razor edit | Managed rerun passed two clicks on each of two Razor revisions with 204 Wasm responses per run. Interpreter Build only; Publish/AOT/trimming/hot reload unqualified |
| **Blazor Server** | macOS ARM64 [`blazor`](../tests/graph_build/Applications/README.md) verified SSR, `StartCircuit`, clean rebuild and Razor edit with `GraphBuild action` | Browser events and Publish outside scope |
| **SDK & runtime locks** | `sdk_locks`, `runtime_locks` on Ubuntu 26.04 ARM64 + `//tests/integration:sdk_repository` checks | Verified release metadata and `MODULE.bazel.lock` |

On Debian 13 ARM64 with SDK 11.0.101 and Bazel 9.4.0, `bazelisk test //tests/integration:catalog_web //tests/integration:sdk_web --jobs=1` compared Publish outputs from ordinary MSBuild, graph MSBuild and Bazel. Both fixtures passed, including edits and recovery. The comparisons retain file hashes and normalize only Last-Modified headers in the static asset manifest.

Razor embeds the absolute page path in generated checksum directives before C# applies `PathMap`. The two Linux fixtures declare a custom target that passes `/proc/self/cwd/Pages/Index.cshtml` to Razor with shared compilation disabled. Without that fixture adjustment, changing the workspace path changed the web DLL and PDB. These checks do not establish byte identity for arbitrary Razor projects.

### Windows desktop

Native Windows Server 2025 x64 passed the earlier [downloaded-SDK desktop fixture](../tests/fixtures/windows-desktop/README.md) (WPF + WinForms + shared library using downloaded SDK 11.0.100, `retain_intermediates = True`): compiled XAML/BAML, STA button events, and shared-library + XAML edit invalidation. Interactive rendering, designers, Publish, and ARM64 desktop remain unqualified.

#### Building desktop libraries from source

Upstream .NET 11 Release x64 controls on `win25-vs2026` (MSBuild 18.13, SDK `11.0.100-rc.1.26425.128`) passed WinForms (5,375 hashed outputs) and WPF (1,784 outputs), plus 24,731 unit tests across `System.Windows.Forms.Primitives`, `System.Xaml`, and `WindowsBase` (24 skips, 0 failures; DrtXaml excluded due to upstream NU1015/NU1201).

The [WPF control inventory](../tests/graph_build/upstream/wpf/inventory.md) identifies 29 managed DLLs, 169 satellites, 23 references and six native DLLs (two builds, two package copies and two redistributables). On macOS ARM64 the [handcrafted reference graph](../tests/graph_build/upstream/wpf/inventory.md#build-only-the-handcrafted-references) passed Init, Build and Sync `--check` with Bazel 9.3.3, SDK 11.0.100-rc.1.26425.128, 28 projects and 14 packages. All 23 reference names matched the control and all 23 hashes differed.

**WPF source packs.** On Windows Server 2025 x64 the [pack build](../tests/graph_build/upstream/wpf/inventory.md#compose-wpf-packs) passed twice. At `401be2b3` it reused the fresh 91-project graph in 41.420 s. The two local actions bootstrapped and ran the pack tool. All 228 graph owner paths retained their hashes. Both XML inventories and all 227 DLLs matched the owner receipt and source bytes, including both copies of the same IJW host. Against the upstream control, SHA-256 matched 169/169 satellites, 3/6 native DLLs, 0/29 managed DLLs and 0/23 references. The reference owners use the graph's x64 configuration.

**WPF source app.** On Windows Server 2025 x64 the [SDK-style consumer](../tests/graph_build/upstream/wpf/inventory.md#build-and-run-a-wpf-consumer) built the source graph in a fresh output base and disk cache. BAML and Sync `--check` passed. The driver verified seven compiler paths and hashes, 29 app-local host bindings and all 204 staged runtime hashes. Fourteen loaded WPF modules matched their selected paths and hashes, including DirectWriteForwarder and wpfgfx. On an STA thread two XAML-bound clicks produced `desktop-v1:2`. Software rendering of the left-aligned swatch returned the expected BGRA pixel `A06020FF`. A disposable copy also ran. Removing PresentationFramework.dll triggered its missing-product guard. [Independent XAML, shared C# and framework edits](performance.md#wpf-source-edits-on-windows-x64) passed, including all reverts and recovery in a fresh output base on the same host.

**WPF graphics toolset.** The [runtime driver](../tests/graph_build/upstream/desktop11.md#wpf-runtime-graph) pins MSVC 14.51.36260 independently of the 14.52.37025 redistributable. With the same upstream WPF source and app, swapping only `wpfgfx_cor3.dll` gave five successful VisualBrush launches with 14.51.36260 and five access violations (`0xc0000005`) with 14.52.37032. This comparison does not isolate a compiler defect.

On Windows Server 2025 x64, `Build.cs --runtime` with the documented arguments built 91 projects while the host default remained 14.52.37025. The packs matched all 228 graph owner paths for 227 DLLs. Separate SDK-built probes using these packs rendered the swatch directly and through a VisualBrush. Both passed five launches each in Session 0 and five each on the interactive desktop. Each launch verified two XAML clicks, the loaded graphics DLL hash and pixel `A06020FF` with STA software rendering. This check does not cover hardware rendering.

Windows Bazel graphs (`//tests/desktop:winforms`, `//tests/desktop:wpf`; see [desktop11.md](../tests/graph_build/upstream/desktop11.md#windows-bazel-graphs)) passed Init, Build, zero-spawn repeat, Sync `--check`, and matched all 24,731 control unit tests when swapping each Bazel-built DLL into the control suite:

| Bazel graph | Projects | NuGet archives | DLL paths | Identical SHA-256 (resource DLLs) |
| --- | ---: | ---: | ---: | ---: |
| WinForms + Drawing/VB facades | 12 | 51 | 252 | 195 |
| WindowsBase | 6 | 24 | 32 | 26 |
| PresentationBuildTasks | 1 | 9 | 14 | 13 |

**Portable desktop checks.** On macOS ARM64 with SDK 11.0.100, the [desktop driver](../tests/graph_build/DesktopQualification/README.md) passed `self-test`. The selector and layout verifier built from their declared project inputs. A disposable Bazel consumer verified one synthetic file per role and rejected a runtime file after its bytes changed. Synthetic WinForms products supplied 22 references, 74 runtime DLLs and the runtime receipt. The checks also exercised WPF pack ownership, compiler and host selection, pre-load guards, suite comparisons and edit invalidation rules. Run `bazelisk test //tests/suites:desktop_qualification` for the same controls. The managed driver still needs native Windows x64 qualification for application execution, upstream tests and full edit runs.

**WinForms source packs.** On macOS ARM64, [the six-entry consumer fixture](../tests/graph_build/upstream/winforms-direct.md) used Bazel 9.3.3 and SDK 11.0.100-rc.1.26425.128. A fresh `bazel run //:sync` built 15 projects. `bazel build //:graph //:forms_reference_pack //:forms_runtime_pack` and Sync `--check` passed. All 22 compiler paths and hashes matched. PE inspection verified seven reference assemblies and 15 implementation references. Replacing the Forms reference with its implementation failed verification. Against the Windows x64 control, SHA-256 matched 0/13 source DLLs, 9/9 package DLLs and 26/52 satellites. The WinForms dependencies had no native assets. SDK pack installation remains unverified.

**WPF upstream tests.** On noninteractive Windows Server 2025 x64,
[System.Xaml and WindowsBase](../tests/graph_build/upstream/wpf/suites.md#noninteractive-windows-results)
matched the historical control on upstream and graph products. The added
PresentationCore suite failed the same two ContextColor tests on both.
Each side passed 24,355 tests, failed two, skipped 31 and left zero unrun
across the three suites. The comparison exited 1.
See [timings](performance.md#wpf-upstream-test-runs).

**WinForms upstream tests.** In noninteractive Windows Server 2025 Session 0,
[the paired comparison](../tests/graph_build/upstream/winforms-suites.md#noninteractive-windows-results)
failed with the same three input and screen tests on upstream and graph
products. Each side passed 2,192 tests, skipped 22 and left zero unrun,
including 872 passes from the added Core suite. The earlier Primitives
control had no failures. See [timings](performance.md#winforms-upstream-test-runs).

**WinForms source app.** On Windows x64, the [direct consumer](../tests/graph_build/upstream/winforms-direct.md#run-on-windows-x64) passed with the same pins and a fresh local disk cache. Both packs built, Sync `--check` passed and all 22 compiler reference and loaded DLL paths and SHA-256 values matched their selected roles. The app verified 52 satellite hashes, ran on an STA thread, created form and button handles and handled two clicks. A disposable copy also ran. Removing System.Windows.Forms.dll from that copy triggered the missing-product guard before success. This covers a noninteractive session with the source DLLs beside the app. [Independent edits](performance.md#winforms-source-edits-on-windows-x64) to the form resource, shared library and upstream button implementation passed, including all reverts and local disk cache recovery. Interactive rendering remains unverified.

**Combined source app.** On Windows Server 2025 x64 the [combined consumer](../tests/graph_build/upstream/wpf/inventory.md#combine-wpf-and-winforms) used both source graphs and the WPF consumer's local disk cache. BAML, Sync `--check`, 29 compiler paths and hashes, 51 app-local host bindings and 278 staged DLL hashes passed. One STA thread exercised both windows, including the form and button handles, two clicks per framework and the `A06020FF` software-rendered pixel. The driver verified loaded paths and hashes for WPF modules and all 22 WinForms assemblies. Two disposable copies launched successfully. Removing PresentationFramework.dll in one and System.Windows.Forms.dll in the other triggered the respective startup guards. This covers separate windows in one process. Cross-framework control hosting remains unverified.

**WPF C++/CLI (experimental).** On Windows x64, the [desktop host](api.md#experimental-ccli-dependencies), SDK 11.0.100-rc.1.26425.128 and the earlier MSVC 14.52.37025 toolset built the 27-project [PresentationFramework graph](https://github.com/dotnet/wpf/tree/ae7ab9b222d2af2bfb33cef2ee008252b49b5a2f), including DirectWriteForwarder and PresentationCore. A [fresh build](../tests/graph_build/upstream/desktop11.md#presentationframework-with-ccli) from pinned sources and installed VS 2026 Build Tools used 29 NuGet archives and nine declared tool layouts, including a private desktop resolver and source-built net472 PresentationBuildTasks. Bazel ran 12 local and 12 internal actions in 719.9 s, excluding acquisition and preparation. PresentationCore and PresentationFramework matched the earlier diagnostic build by SHA-256. DirectWriteForwarder differed. The default .NET host fails the VC task (MSB4018).

On a fresh Windows x64 build, [the generated input checks](../tests/graph_build/upstream/desktop11.md#check-generated-sources-and-markup) found four generated C# filenames and their SHA-256 digests in the native PDBs. The checks search for each independently. They verified 26 XML lookups, three System.Xaml namespace cases, 2,641 embedded strings, four fonts, one color profile and two cursors. The graph has no XAML pages. A separate fixture loaded the source-built markup and resource tasks, generated the expected field and event hookup and embedded different BAML bytes for two XAML inputs. This does not test rendering or cache invalidation.

In the earlier diagnostic workspace, repeating `bazel build //:graph --disk_cache="$cache" --output_groups=+workspace,+diagnostics --action_env=RULES_MSBUILD_GRAPH_SINGLE_NODE=1` with a fresh output base on the same host yielded 12 disk hits including `MSBuildGraph`, with no local spawns. All 182 workspace files, 214 directories and the report matched. Full output reproducibility and cross-host recovery remain unverified.

Sync accepts Ribbon’s `Microsoft.Net.Sdk` spelling when MSBuild resolves it. Only the base SDK name ignores case during project validation. Use `Microsoft.NET.Sdk` on case-sensitive filesystems and for automatic Restore inference. On macOS ARM64, `bash scripts/test-managed.sh -method SyncContracts.ResolvedBaseSdkAllowsRibbonCasing` passed Sync and `--check` on a minimal project.

**WPF runtime graph (experimental).** On Windows x64 the [runtime driver](../tests/graph_build/upstream/desktop11.md#wpf-runtime-graph) built 91 projects with the same pins, 35 NuGet archives and ten tool bindings. A fresh run at `401be2b3` took 1,210.837 s for the Bazel build (12 local and 12 internal actions), excluding acquisition, lock generation and Sync. Compared with the earlier run that reused the tool stage and locks, PresentationCore, PresentationFramework and all three redistributable or transport copies matched by SHA-256. DirectWriteForwarder, System.Printing, wpfgfx and PenImc differed. All 205 runtime owner paths matched the control, including two identical IJW copies. SHA-256 matched all 169 satellites, PresentationNative, D3DCompiler and the VC runtime. The 29 managed DLLs, wpfgfx, PenImc and the RC1 IJW host differed. The graph uses the DncEng transport package for PresentationNative and bilinearspan.lib. This checks runtime inventory and the declared redistributable and PresentationNative copies. It does not establish reproducibility.

**WPF native Restore (experimental).** On macOS ARM64, `bash scripts/test-managed.sh -method NuGetUpdate.MixedCppHelpersRestoreOnlyTheirDeclaredProject` passed update, offline Sync and Build with synthetic C++/CLI and native projects. Native owners accepted empty and `Unknown` Restore styles. Duplicate restores, crossed helper paths and `PackageReference` owners failed. `bash scripts/test-managed.sh -method SyncInputs.NativeBindingsUseDeclaredLayoutRoots` verified separate `WindowsSdkDir` and `Windows10SdkPath` bindings to the same layout through Sync and Build.

On macOS ARM64, `bazelisk test //tests/suites:managed_SyncInputs //tests/suites:managed_NuGetUpdate` exercised ordinary Restore, standalone helpers and Build. The portable desktop host ran unrelated initial targets during Restore and the generator during Build despite an inherited [restore marker](api.md#experimental-ccli-dependencies). A stale intermediate file still failed graph execution. A synthetic owner using the pinned WPF graphics imports and a restore-only override produced four processed includes only at Build. This check did not run Windows shader or trace tools.

### Graph editor snapshots

The [managed exporter](../examples/graph-editor/README.md) writes a static `graph.slnx` from `DesignTimeBuild`. Run `bazelisk test //tests/suites:design_time //tests/suites:application_qualification` and the [cold and edited checks](../tests/graph_build/Applications/README.md). On macOS ARM64 with SDK 11.0.101, the managed self-test preserved literal compiler arguments, rejected ambiguous and in-tree exports, left the producer read-only and skipped invalid authored imports. It checked Zed arguments using a placeholder server.

On Debian 13 ARM64, both the cold and edited three-project exports passed. After injecting a missing import into the copied props file, MSBuild returned the expected compiler arguments from every descriptor without compiling DLLs.

Earlier interactive checks with Zed 1.28.1 and `csharp-ls` 0.29.0 verified hover, cross-project Go to Definition, preprocessor-symbol switching and unsaved edits. Those results predate the managed exporter and the current 0.30.0 server pin. Refresh snapshots manually. Writeback, analyzers, designers and the Windows launcher remain unqualified.

### Local Debug watch and hot reload

On macOS ARM64 ([`watch`](../tests/graph_build/Applications/README.md)), `debug_source_root` enabled `dotnet watch` managed hot reload (same PID/state, unchanged disk artifacts), `Ctrl+R` graph rebuild/restart, and `--no-hot-reload` automatic restart. The pre-retirement run verified local project-cache misses across mappings; the managed probe checks distinct Bazel action outputs across mappings and rejects invalid roots/modes. macOS ARM64 C# method-body edits only (no rude edits, Razor/UI hot reload, IDE debugger, or coverage integration).

## Cache diagnosis and maintenance

**Building repository tools.** On macOS ARM64 with Bazel 9.4.0 and SDK 11.0.101, a fresh consumer built [Integration.csproj](../tests/integration/Integration.csproj) and a context probe together with `msbuild_sync(contract_only = True)` and `msbuild_graph`. The integration launcher echoed its argument with `.hidden` supplied through `data_paths`. The repeat build executed no MSBuild actions. The bootstrap tools still need to exist before this graph can run. Register a real compiler separately from the repository’s synthetic analysis toolchain for a self-hosted suite.

**Profiling and process reuse.** [Bazel profiles](api.md#profile-a-build) show action spans. In one process, [MSBuildContext](../tools/MSBuildContext.cs) rejected a second SDK path. Configuring workload resolution off for one request left it off for the next request using defaults. Persistent workers need isolation of SDK binding and process state before they can safely reuse the engine.

- **Cache diagnosis** — Record the commit, SDK and Bazel versions, platform and command. Keep the first failure and test recovery with a fresh output base. Use `--execution_log_json_file=PATH` to count recorded actions and cache hits by mnemonic.
- **MSBuild diagnostics** — Request `--output_groups=+diagnostics` for the structural graph report. For compiler invocation details, enable `debug_binlog = True` on the graph and inspect `report.binlog`. Bazel profiles measure whole actions. They cannot recover timings for internal MSBuild phases or count compiler calls inside Sync.
- **Security & dependency triage.** Maintainers pin bootstrap tools and package catalogs with fresh-environment validation before release. The [archived benchmark runner](../benchmarks/README.md#archived-external-benchmark-runner) includes its own dependency pins.

## Clean-build reproducibility

On macOS ARM64 with Bazelisk 1.31.0, Bazel 9.4.0 and downloaded SDK 11.0.101, the following controls compared separately executed actions with disk and remote action caches disabled. Use `bazelisk clean` before each build or independent output bases. Verify the expected spawns in separate `--execution_log_json_file` logs.

| Check | Observed result |
| --- | --- |
| Graph report | Two builds of `//tests/suites:smoke_build --extra_toolchains=@test_dotnet//:all --output_groups=+diagnostics` produced identical default `report.json` hashes. With the released v0.1.1 launcher, enabling `debug_binlog` added a binary log and preserved the JSON bytes. `//tests/suites:graph_report` also checked DLL parity. |
| Staged and direct graphs | Built a two-project App → Lib fixture using the released launcher with `bazelisk build //:direct //:staged --output_groups=+diagnostics`. Eight graph actions ran over two clean builds. All 22 files matched between builds. The nine non-report outputs in each mode also matched across modes. |
| NuGet Pack | Two clean builds of the smoke fixture with `target = "Pack"` produced identical packages. All six ZIP entries used the 1980 epoch and their uncompressed bytes matched the original package. `//tests/suites:graph_packaging_outputs` also checked symbols and unversioned packages. |
| Bootstrap | Two fresh builds each with the released launcher and shell fallback matched all four DLLs across runs and launchers. The former native driver used its production source in a .NET 11 fixture. This check excludes PDBs. |
| Output ordering | Six permutation tests failed on the old writers. `bazelisk test //tests/suites:{managed_RuntimeLayouts,managed_RuntimeRecipes,graph_packaging_outputs} --nocache_test_results` passed after sorting runtime and split graph metadata and developer pack manifests. The pack fixtures used synthetic assemblies. |

**Graph Restore on Ubuntu ARM64.** In an Ubuntu 26.04.1 ARM64 guest with Bazel 9.4.0 and SDK 11.0.101, build [quickstart](../examples/quickstart/README.md) with `bazelisk --batch --output_base=DIR build //:graph //:app //:tests --output_groups=+diagnostics --spawn_strategy=linux-sandbox`. For a separate one-project fixture with [prepared Restore](api.md#prepare-restore-for-a-whole-graph), use `//:restore //:graph`. Use three fresh output bases. Disable cache reads for the producer, disable both action caches for the independent build and require remote hits for the read-only consumer.

All 21 quickstart and 13 prepared files matched by hash and executable bits across the three builds, including diagnostics and the Restore manifest. The loopback HTTP consumer recovered six and three actions respectively, with 286 successful GETs and no writes. The comparison covers the declared graph and Restore outputs. It excludes Bazel response files and cross-host recovery.

**Standalone managed graphs.** Runtime 11.0.1 uses `DeterministicSourcePaths=true` so ILLink preserves the compiler’s mapped PDB path when rewriting symbols. With SDK 11.0.101 and Bazel 9.4.0 on Ubuntu 26.04.1 ARM64, all 576 DLLs that previously exposed the sandbox directory now use `/_/workspace/`. The audit found no physical workspace or output-base paths in the declared outputs, including the Restore manifest, 25,949 PDB document records and 338 embedded sources. The scanned symbols contained no Source Link payloads.

Run this in [standalone-aspnet-11](../examples/standalone-aspnet-11/README.md) with a fresh output base for each build. To check [standalone-runtime-11](../examples/standalone-runtime-11/README.md) separately, omit the web graph and both reference packs.

```bash
bazelisk --batch --ignore_all_rc_files --output_base="$base" build \
    @dotnet//:sync @dotnet//:restore @dotnet//:graph \
    @@rules_msbuild++dotnet+dotnet_web//:graph \
    @dotnet//:Microsoft.NETCore.App.Ref @dotnet//:Microsoft.AspNetCore.App.Ref \
    --extra_toolchains=@@rules_msbuild++dotnet+dotnet_bootstrap//:sdk_registered \
    --output_groups=+diagnostics --jobs=2 --spawn_strategy=linux-sandbox \
    --disk_cache= --lockfile_mode=off --execution_log_json_file="$log"
```

For HTTP recovery, add `--remote_cache="$url" --remote_cache_async=false` and use `--remote_accept_cached=false` on the producer. On each consumer, require hits with `--remote_upload_local_results=false --experimental_remote_require_cached`. For the independent build, disable remote caching with `--remote_cache=`. The two clean builds ran all 12 spawns locally in `linux-sandbox`. All 13,757 files in the comparison matched by SHA-256 and mode, including the 682 that differed before the fix.

The read-only consumers recovered 12/12 actions and 13,757 matching files for the combined graph, and 7/7 actions and 13,168 matching files for the runtime subset. The loopback cache served 49,985 successful GETs with no writes during recovery. This covers managed outputs on one host and excludes native compilation.

On Ubuntu 26.04.1 ARM64, the same direct and staged fixture reproduced all 22 declared files across two fresh guests. Two fresh guests also built the former [`@dotnet//:driver` target](https://github.com/keegan-caruso/msbuild-bazel/tree/d7a813f3/msbuild/source_sdk) in [source-sdk-app](../examples/source-sdk-app/README.md) with the 10.0.400 controller. The two `Driver.dll` hashes matched. For the earlier Ubuntu native control at [`e798193b`](https://github.com/keegan-caruso/msbuild-bazel/tree/e798193b), expose `dotnet_native` in `use_repo` in `examples/standalone-runtime-11` and run the following in two clean guests with the same pinned inputs.

```sh
bazelisk --batch build @dotnet_native//:runtime_host @dotnet_native//:runtime_libraries --jobs=1 --disk_cache= --remote_cache=
```

All 11 outputs matched across the two builds of runtime 11.0.1, including the host files, five shared libraries and two archives. CoreCLR was outside this comparison.

**SDK and runtime distribution archives.** On Debian 13 ARM64 with Bazel 9.4.0, `bazelisk test //tests/suites:managed_SourceSdkArchiveTests` checked read-only runtime modes, ordered SDK members, original permissions, empty directories and relative links with an empty tool search path for the new commands. A separate `linux-sandbox` fixture supplied the downloaded SDK 11.0.101 to the [archive action](api.md#build-sdk-110101-from-source). All 5,326 entries (426 links) and a three-entry runtime fixture matched GNU tar after extraction by path, content, mode, owner, modification time and link target. The runtime inventory matched the GNU tools byte for byte. Compressed bytes differ from GNU tar.

For the full and split [VMR builds](#net-11-vmr-on-linux-arm64), `bazelisk build @dotnet//:archive` ran just the archive action and produced identical archives. Python 3.13 read the GNU access timestamp as a path prefix. The corrected writer omits the optional access and change timestamps. Two direct `dotnet ArtifactTools.dll sdk-archive LAYOUT OUTPUT sdk.modes` runs with SDK 10.0.405 repacked the extracted full installer identically. Python 3.13.5, GNU tar 1.35 and bsdtar 3.7.4 verified all 5,833 entries including the root, with matching paths, types, modes, links, sizes and file digests. The correction was tested separately from the full rebuild.

For source SDK reports, `bazelisk test //tests/suites:source_sdk_host` produced identical GNU tar bytes after varying the clock, repository order and permissions. A synthetic SDK 11.0.101 pack and restore on macOS produced identical packages and `.deps.json` files using either explicit VMR properties or inherited environment values. The recorded SHA-512 matched the package. The full VMR build and third-party packaging steps remain unverified.

## Limits

- Linux graph, standalone native runtime and VMR SDK actions use Bazel’s execution strategy. Source builds require the pinned worker image. A local cache test does not qualify remote execution.
- Unknown SDKs/workloads, signing, ReadyToRun parity, and whole-repo upstream runtime/native parity are unqualified.
- Custom task/analyzer/generator reads, package side effects, and output ownership require explicit contracts; Build compiler selections do not qualify Pack/Publish.
- Build only trusted projects. Sandboxing and graph isolation provide different guarantees. Tree exports reject project-authored symlinks; Bazel may symlink exact split file exports.
- HTTP cache publication lacks atomic divergent-writer guarantees. Executable-test sharding is unsupported.

## Historical qualification

Pre-retirement evidence (Bazel 8.8–9.3.2, retired platform workers, and retired project cache / snapshots) is archived at pinned revisions [`890ad4d6`](https://github.com/keegan-caruso/msbuild-bazel/blob/890ad4d6/docs/support.md#historical-qualification), [`a7c86358`](https://github.com/keegan-caruso/msbuild-bazel/blob/a7c86358984de8c60915fca651fb8a525895a0f3/docs/support.md), and [`6cb6a95`](https://github.com/keegan-caruso/msbuild-bazel/blob/6cb6a95/docs/support.md). Commands using retired caches or workers require those revisions.

| Archived area | Scope & pinned record |
| --- | --- |
| <a id="downloaded-sdk-platforms"></a>Downloaded SDK platforms (Linux ARM64 / Rosetta x64) | Bazel 8.8/9.3.0 & SDK 10.0.400 controls ([`890ad4d6`](https://github.com/keegan-caruso/msbuild-bazel/blob/890ad4d6/docs/support.md#downloaded-sdk-platforms)) |
| Early runtime probes | Use the [two-assembly source host](https://github.com/keegan-caruso/msbuild-bazel/blob/7e22cd67609f6ae5e1606fcae9dcf6e578c2db3b/docs/graph-cache-plan.md#graph-backed-source-host-checkpoint), [partial application](https://github.com/keegan-caruso/msbuild-bazel/blob/7e22cd67609f6ae5e1606fcae9dcf6e578c2db3b/docs/runtime-graph-application.md) and [raw native subset](https://github.com/keegan-caruso/msbuild-bazel/blob/7e22cd67609f6ae5e1606fcae9dcf6e578c2db3b/docs/runtime-pipelines.md#reproduce) instructions with their original checkout. |
| SDK 10 ARM64 component experiments | Use the [pinned qualification checkout](https://github.com/keegan-caruso/msbuild-bazel/tree/3ddc13ed/tests/source_sdk) for CommandLine replay, component edits and SDK archive recovery. The [current recipe](../tests/source_sdk/LINUX_ARM64_11.md) targets .NET 11. |
| <a id="native-ubuntu-2604-x64-sdk"></a>Native Ubuntu 26.04 x64 SDK 10 & NativeAOT | Bazel 9.3.2 VMR 10.0.100 producer, cross-host HTTP recovery, and x64 NativeAOT Publish ([`890ad4d6`](https://github.com/keegan-caruso/msbuild-bazel/blob/890ad4d6/docs/support.md#native-ubuntu-2604-x64-sdk)) |
| <a id="complete-source-runtime-product"></a>Complete source-runtime 10.0.0 & <a id="declared-native-preparation"></a>native preparation | Native Ubuntu 26.04 x64 & ARM64 setup, HTTP recovery, and locked `.deb` toolchain assembly ([`890ad4d6`](https://github.com/keegan-caruso/msbuild-bazel/blob/890ad4d6/docs/support.md#complete-source-runtime-product), [`declared-native-preparation`](https://github.com/keegan-caruso/msbuild-bazel/blob/890ad4d6/docs/support.md#declared-native-preparation)) |
| <a id="unchanged-jit-tests"></a>Unchanged JIT tests & connected runtime workflow | 543-config/481-compilation runtime slice (118,952 tests, 64 skips) and 6 CoreRun JIT tests on Bazel 8.8–9.3.0 ([`890ad4d6`](https://github.com/keegan-caruso/msbuild-bazel/blob/890ad4d6/docs/support.md#unchanged-jit-tests)) · [archived harness](https://github.com/keegan-caruso/msbuild-bazel/tree/3ddc13ed/tests/graph_build/upstream) |
| Project cache, workers, NuGet/runtime controls | Retired project qualification cache, publication, workers, and Bazel 8.8–9.3.2 integration runs ([`890ad4d6`](https://github.com/keegan-caruso/msbuild-bazel/blob/890ad4d6/docs/support.md#historical-qualification)) |

### Orchard and Web SDK diagnostics

Set `RULES` to a disposable checkout of [`55a69e0a`](https://github.com/keegan-caruso/msbuild-bazel/tree/55a69e0a3a51d872fca17b530202d2292c92a9e9/tests/graph_build/upstream), the last main revision before this retirement series. All three scripts and `qualify.py` match the versions immediately before the probes were removed. Run on Linux with Python 3 and absolute paths. For the two isolated net10.0 probes, point `SDK10` at a .NET 10 SDK and run from outside the checkout to avoid its SDK pin. Use an Orchard source tree with the original `Guid.NewGuid()` interceptor.

```sh
probes="$RULES/tests/graph_build/upstream"
export RULES_MSBUILD_DOTNET_ROOT="$SDK10"
python3 "$probes/generator_determinism.py" \
  "$ORCHARD/src/OrchardCore/OrchardCore.SourceGenerators/ArgumentsFromInterceptor.cs" generator.json
python3 "$probes/static_web_cache.py"
```

For the adapted API edit, point `SDK11` at SDK 11.0.101 and use a restored disposable Orchard workspace, its graph contract and a Release GraphBuild runner matching the contract. The wrapper patches the generator temporarily. Remove its obsolete `--profile` argument in the disposable checkout because the managed `edits` command rejects it.

```sh
cd "$RULES"
export RULES_MSBUILD_DOTNET_ROOT="$SDK11"
sed -i "s/, '--profile'//" "$probes/orchard_deterministic.py"
python3 "$probes/orchard_deterministic.py" "$ORCHARD" "$CONTRACT" "$RESULTS" --runner "$RUNNER"
```
