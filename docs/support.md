# Support and limits

Current pins: Bazel **9.4.0**, Bazelisk **1.31.0**, .NET SDK **11.0.101**, runtime **11.0.1**.

## Platform support matrix

| Execution host | Downloaded SDK builds & tests | Cache & RBE | Source SDK & runtime | Key limits |
| --- | --- | --- | --- | --- |
| **macOS ARM64** | Qualified (Build, Pack, Publish, `init`, MTP/VSTest, sharding, Coverlet) | Local, HTTP cache, Linux RBE client | Host for Debian 13 ARM64 Apple Container guests | Linux checks run in an ARM64 guest |
| **Debian 13 ARM64** | Qualified (quickstart, web/Razor, MTP/VSTest, standalone runtime) | Same-guest HTTP recovery, downloaded-SDK RBE worker | Qualified (full & split VMR SDK 11.0.101, standalone CoreCLR 10.0.16 / 11.0.1, ASP.NET Core 11, developer packs, F#/VB) | Clang 22.1.8; cross-host recovery & source-build RBE unqualified |
| **Linux x64** | Qualified (downloaded SDK quickstart) | RBE & HTTP cache | Tested on Debian 13 (full VMR SDK 11.0.101) | Source builds tested with network-isolated Bubblewrap and `processwrapper-sandbox`; component SDK, `linux-sandbox`, and source-build RBE unqualified |
| **Windows x64** (Server 2025) | In progress (ordinary graphs, MTP/VSTest, downloaded & experimental source WPF/WinForms) | Loopback RBE (Buildbarn) | Experimental WinForms/WPF source packs | No filesystem isolation; sharding and coverage unqualified |
| **Windows ARM64** | In progress (ordinary graphs, MTP/VSTest, quickstart) | Unqualified | Unqualified | Desktop and launchers unqualified |

## Qualified SDKs and test frameworks

- **Project SDKs:** `Microsoft.NET.Sdk`, `.Web`, `.Razor`, `.Worker`, plus locked package SDKs (`Traversal`, `NoTargets`, `IL`, `Arcade`). Requires C# 12+, .NET 10+, MSBuild 18+ (SDKs 8/9 and unknown workloads unsupported).
- **Languages:** C# (full, including reference inference and `compileGlobs`), F# and VB (Build/Publish/source SDK; reference inference and `compileGlobs` are C#-only).
- **Desktop & web:** Avalonia Desktop, Blazor Wasm (interpreter Build), Blazor Server, Windows WPF & WinForms ([windows-desktop](../tests/fixtures/windows-desktop/README.md)).
- **Test protocols:** `executable`, `mtp` (`xunit.v3.mtp-v2`, TRX), `vstest` (xUnit 2, NUnit 4, MSTest 3). Sharding and Coverlet LCOV coverage are qualified on macOS ARM64 only.

<a id="debian-13-arm64-worker-images"></a>

## Debian 13 worker images

Build [managed images](../containers/BUILD.bazel) or [native and source images](../msbuild/source_native/containers/BUILD.bazel) with `--platforms=//containers:linux_arm64` or `--platforms=//containers:linux_amd64`. Each tier includes the preceding tiers. Register the matching execution platform from `@rules_msbuild//msbuild/source_native` (see [CONTRIBUTING.md](../CONTRIBUTING.md#linux-on-apple-silicon) for developer images).

| Image target | x64 / ARM64 platform (`source_native`) | Role |
| --- | --- | --- |
| `//containers:managed_graph_worker` | `managed_graph_x64_platform` / `managed_graph_platform` | .NET shared libs, CA bundle, time zones (shell-less) |
| `//containers:managed_test_worker` | `managed_test_x64_platform` / `managed_test_platform` | Adds Bash and Bazel Linux test utilities |
| `//msbuild/source_native/containers:native_runtime_worker` | `native_runtime_x64_platform` / `native_runtime_platform` | Adds Clang 22, LLD, CMake, Ninja, Python |
| `//msbuild/source_native/containers:source_build_worker` | `source_build_x64_platform` / `source_build_platform` | Adds VMR build and signature verification tools |
| `//containers:apple_container_managed_dev` | — | Managed test image with `bsdtar` and Bazelisk |
| `//msbuild/source_native/containers:apple_container_native_dev` | — | Native runtime image with `bsdtar` and Bazelisk |
| `//msbuild/source_native/containers:apple_container_dev` | — | Source build image with `bsdtar`, Bazelisk and LLDB for SOS |

## Known limits

- **Trust model:** Build only trusted projects. MSBuild graph isolation ≠ Bazel sandboxing; Windows builds and Sync run with caller permissions.
- **Custom build logic:** Custom tasks, analyzers, generators, and package side effects require explicit `mappings.json` contracts; Build compiler selections do not qualify Pack/Publish.
- **NuGet:** `msbuild_nuget_update` supports unambiguous root `NuGet.Config` with public HTTPS V3 feeds only (no auth feeds, custom lock paths, or workloads).
- **Source builds:** Unsigned developer outputs; signing, ReadyToRun parity, and upstream test parity unqualified. Budget 4 CPUs, 12 GiB RAM, and 60 GiB free disk for a fresh VMR build.
- **Exports & caching:** Tree exports reject project-authored symlinks; HTTP caches lack atomic divergent-writer guarantees; executable-test sharding is unsupported.

Historical qualification logs and archived performance reports live in Git history ([`bf9f3fed`](https://github.com/keegan-caruso/msbuild-bazel/blob/bf9f3fed/docs/support.md), [`890ad4d6`](https://github.com/keegan-caruso/msbuild-bazel/blob/890ad4d6/docs/support.md#historical-qualification)).
