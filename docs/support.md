# Support and limits

Current pins: Bazel **9.4.0**, Bazelisk **1.31.0**, .NET SDK **11.0.101**, runtime **11.0.1**, and Native AOT helpers **[native-v0.1.1](https://github.com/keegan-caruso/msbuild-bazel/releases/tag/native-v0.1.1)**.

## Platform support matrix

| Execution host | Downloaded SDK builds & tests | Native AOT helpers | Cache & remote execution | Source SDK & runtime | Key limits |
| --- | --- | --- | --- | --- | --- |
| **macOS ARM64** | Qualified (Build, Pack, Publish, `init`, MTP/VSTest, sharding, Coverlet) | Qualified (`native-v0.1.1`) | Local, HTTP cache, Linux RBE client | Host for Debian 13 ARM64 Apple Container guests | Linux checks run in an ARM64 guest |
| **Debian 13 ARM64** | Qualified (quickstart, web/Razor, MTP/VSTest, standalone runtime) | Qualified (`native-v0.1.1`) | Same-guest HTTP recovery, downloaded-SDK RBE worker | Qualified (full & split VMR SDK 11.0.101, standalone CoreCLR 10.0.16 / 11.0.1, ASP.NET Core 11, developer packs, F#/VB) | Clang 22.1.8; cross-host recovery & source-build RBE unqualified |
| **Linux x64** | Qualified (downloaded SDK quickstart) | Qualified (`native-v0.1.1`) | RBE & HTTP cache | Tested on Debian 13 (full VMR SDK 11.0.101) | Source builds tested with network-isolated Bubblewrap and `processwrapper-sandbox`. Component SDK, `linux-sandbox` and source-build RBE unqualified |
| **Windows x64** (Server 2025) | In progress (ordinary graphs, MTP/VSTest, downloaded & experimental source WPF/WinForms) | Qualified (`native-v0.1.1`; needs VC++ redist) | Loopback RBE (Buildbarn) | Experimental WinForms/WPF source packs | `init`, `update` and `upgrade` use Git Bash with the pinned helpers. Bash fallback has an apostrophe quoting bug. Bare launches await unified `ArtifactTools`. No filesystem isolation. Sharding and coverage unqualified. |
| **Windows ARM64** | In progress (ordinary graphs, MTP/VSTest, quickstart) | Unqualified (fallback) | Unqualified | Unqualified | Same Bash fallback bug; desktop & native helpers unqualified |

## Qualified SDKs and test frameworks

- **Project SDKs:** `Microsoft.NET.Sdk`, `.Web`, `.Razor`, `.Worker`, plus locked package SDKs (`Traversal`, `NoTargets`, `IL`, `Arcade`). Requires C# 12+, .NET 10+, and MSBuild 18+ (SDKs 8/9 and unknown workloads are unsupported).
- **Languages:** C# (full support including reference inference and `compileGlobs`), F# and Visual Basic (Build/Publish/source SDK; automatic reference inference and `compileGlobs` are C#-only).
- **Desktop & web frameworks:** Avalonia Desktop, Blazor WebAssembly (interpreter Build), Blazor Server, Windows WPF & WinForms (see [Windows desktop tests](../tests/fixtures/windows-desktop/README.md)).
- **Test protocols:** `executable`, `mtp` (`xunit.v3.mtp-v2`, TRX reporter), and `vstest` (xUnit 2, NUnit 4, MSTest 3). Sharding and Coverlet LCOV coverage (`coverlet.MTP`, `coverlet.collector`) are qualified on macOS ARM64; Linux, Windows, F#, and directory-source coverage remain unqualified.

<a id="debian-13-arm64-worker-images"></a>

## Debian 13 worker images

Build any [worker image](../containers/BUILD.bazel) for Linux ARM64 or x64 by selecting the target platform. See the [support matrix](#platform-support-matrix) for the source workflows tested on each architecture.

```sh
bazelisk build //containers:native_runtime_worker --platforms=//containers:linux_arm64
bazelisk build //containers:native_runtime_worker --platforms=//containers:linux_amd64
```

| Image target | Role |
| --- | --- |
| `managed_graph_worker` | .NET shared libraries, CA bundle and time zones for direct execution without a shell |
| `managed_test_worker` | Adds Bash and the utilities Bazel uses to run Linux tests |
| `native_runtime_worker` | Adds Clang 22, LLD, CMake, Ninja and Python for native builds |
| `source_build_worker` | Adds VMR build and signature verification tools |
| `apple_container_managed_dev` | Managed test worker with bsdtar and Bazelisk |
| `apple_container_native_dev` | Native runtime worker with bsdtar and Bazelisk |
| `apple_container_dev` | Source build worker with bsdtar, Bazelisk and LLDB for SOS |

See [Linux on Apple silicon](../CONTRIBUTING.md#linux-on-apple-silicon) to choose a developer image.

## Known limits

- **Trust model:** Build only trusted projects. MSBuild graph isolation and Bazel sandboxing are distinct; Windows builds and Sync run with caller permissions.
- **Custom build logic:** Custom tasks, analyzers, source generators, and package side effects require explicit `mappings.json` contracts; Build compiler selections do not qualify Pack/Publish.
- **NuGet acquisition:** `msbuild_nuget_update` supports unambiguous root `NuGet.Config` with public HTTPS V3 feeds; authenticated feeds, custom lock paths, and workloads are unqualified.
- **Source builds:** Produce unsigned developer outputs; signing, ReadyToRun parity, and upstream test-suite parity are unqualified. Allow 4 CPUs, 12 GiB RAM, and 60 GiB free disk for a fresh VMR build.
- **Tree exports & caching:** Tree exports reject project-authored symlinks; HTTP caches lack atomic divergent-writer guarantees; executable-test sharding is unsupported.

## Historical records

Older qualification logs, benchmark reports, and pre-retirement checkpoints are preserved in Git history rather than appended here:

| Record | Pinned revision |
| --- | --- |
| Archived `docs/performance.md` & Bazel 9.3.3 / SDK 11.0.100 logs | [`bf9f3fed`](https://github.com/keegan-caruso/msbuild-bazel/blob/bf9f3fed/docs/support.md) · [`performance.md`](https://github.com/keegan-caruso/msbuild-bazel/blob/bf9f3fed/docs/performance.md) |
| Pre-retirement logs (Bazel 8.8–9.3.2, retired caches/workers, x64 SDK 10) | [`890ad4d6`](https://github.com/keegan-caruso/msbuild-bazel/blob/890ad4d6/docs/support.md#historical-qualification) |
| Orchard & Web SDK Python diagnostic probes | [`55a69e0a`](https://github.com/keegan-caruso/msbuild-bazel/tree/55a69e0a3a51d872fca17b530202d2292c92a9e9/tests/graph_build/upstream) |
