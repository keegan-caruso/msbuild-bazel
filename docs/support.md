# Support and limits

Current pins: Bazel **9.4.0**, Bazelisk **1.31.0**, .NET SDK **11.0.101**, runtime **11.0.1**.

## Platform support matrix

| Execution host | Downloaded SDK builds & tests | Cache & RBE | Key limits |
| --- | --- | --- | --- |
| **macOS ARM64** | Qualified (Build, Pack, Publish, `init`, MTP/VSTest, sharding, Coverlet) | Local, HTTP cache, Linux RBE client | Linux checks run in an ARM64 guest |
| **Debian 13 ARM64** | Qualified (quickstart, web/Razor, MTP/VSTest, standalone runtime) | Same-guest HTTP recovery, downloaded-SDK RBE worker | Clang 22.1.8; cross-host recovery & source-build RBE unqualified |
| **Linux x64** | Qualified (downloaded SDK quickstart) | RBE & HTTP cache | Source builds tested with network-isolated Bubblewrap and `processwrapper-sandbox`; component SDK, `linux-sandbox`, and source-build RBE unqualified |
| **Windows x64** (Server 2025) | In progress (ordinary graphs, MTP/VSTest, downloaded & experimental source WPF/WinForms) | Loopback RBE (Buildbarn) | No filesystem isolation; sharding and coverage unqualified |
| **Windows ARM64** | In progress (ordinary graphs, MTP/VSTest, quickstart) | Unqualified | Desktop and launchers unqualified |

## Qualified SDKs and test frameworks

- **Project SDKs:** `Microsoft.NET.Sdk`, `.Web`, `.Razor`, `.Worker`, plus locked package SDKs (`Traversal`, `NoTargets`, `IL`, `Arcade`). Requires C# 12+, .NET 10+, MSBuild 18+ (SDKs 8/9 and unknown workloads unsupported).
- **Languages:** C# (full, including reference inference and `compileGlobs`), F# and VB (Build/Publish/source SDK; reference inference and `compileGlobs` are C#-only).
- **Desktop & web:** Avalonia Desktop, Blazor Wasm (interpreter Build), Blazor Server, Windows WPF & WinForms ([windows-desktop](../tests/fixtures/windows-desktop/README.md)).
- **Test protocols:** `executable`, `mtp` (`xunit.v3.mtp-v2`, TRX), `vstest` (xUnit 2, NUnit 4, MSTest 3). Sharding and Coverlet LCOV coverage are qualified on macOS ARM64 only.

<a id="debian-13-arm64-worker-images"></a>

## Debian 13 worker images

The [private source repository](https://github.com/keegan-caruso/msbuild-bazel-source/blob/main/docs/support.md) contains worker image recipes and the source-build platform matrix. Core managed execution platforms remain under `//containers`.

## Known limits

- **Trust model:** Build only trusted projects. MSBuild graph isolation ≠ Bazel sandboxing; Windows builds and Sync run with caller permissions.
- **Custom build logic:** Custom tasks, analyzers, generators, and package side effects require explicit `mappings.json` contracts; Build compiler selections do not qualify Pack/Publish.
- **NuGet:** `msbuild_nuget_update` supports unambiguous root `NuGet.Config` with public HTTPS V3 feeds only (no auth feeds, custom lock paths, or workloads).
- **Exports & caching:** Tree exports reject project-authored symlinks; HTTP caches lack atomic divergent-writer guarantees; executable-test sharding is unsupported.

Historical qualification logs and archived performance reports live in Git history ([`bf9f3fed`](https://github.com/keegan-caruso/msbuild-bazel/blob/bf9f3fed/docs/support.md), [`890ad4d6`](https://github.com/keegan-caruso/msbuild-bazel/blob/890ad4d6/docs/support.md#historical-qualification)).
