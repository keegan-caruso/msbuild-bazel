# Support and limits

Current pins: Bazel **9.4.0**, Bazelisk **1.31.0**, .NET SDK **11.0.101**, and runtime **11.0.1**.

## Platform support matrix

| Execution host | Downloaded SDK builds & tests | Cache & remote execution | Key limits |
| --- | --- | --- | --- |
| **macOS ARM64** | Qualified (Build, Pack, Publish, `init`, MTP/VSTest, sharding, Coverlet) | Local, HTTP cache, Linux RBE client | Linux checks run in an ARM64 guest |
| **Debian 13 ARM64** | Qualified (quickstart, web/Razor, MTP/VSTest) | Same-guest HTTP recovery, downloaded-SDK RBE worker | Cross-host recovery unqualified |
| **Linux x64** | Qualified (downloaded SDK quickstart) | RBE & HTTP cache | `linux-sandbox` unqualified |
| **Windows x64** (Server 2025) | In progress (ordinary graphs, MTP/VSTest, downloaded & experimental source WPF/WinForms) | Loopback RBE (Buildbarn) | No filesystem isolation. Sharding and coverage unqualified. |
| **Windows ARM64** | In progress (ordinary graphs, MTP/VSTest, quickstart) | Unqualified | Desktop and launchers unqualified |

## Qualified SDKs and test frameworks

- **Project SDKs:** `Microsoft.NET.Sdk`, `.Web`, `.Razor`, `.Worker`, plus locked package SDKs (`Traversal`, `NoTargets`, `IL`, `Arcade`). Requires C# 12+, .NET 10+, and MSBuild 18+ (SDKs 8/9 and unknown workloads are unsupported).
- **Languages:** C# (full support including reference inference and `compileGlobs`), F# and Visual Basic (Build/Publish; automatic reference inference and `compileGlobs` are C#-only).
- **Desktop & web frameworks:** Avalonia Desktop, Blazor WebAssembly (interpreter Build), Blazor Server, Windows WPF & WinForms (see [Windows desktop tests](../tests/fixtures/windows-desktop/README.md)).
- **Test protocols:** `executable`, `mtp` (`xunit.v3.mtp-v2`, TRX reporter), and `vstest` (xUnit 2, NUnit 4, MSTest 3). Sharding and Coverlet LCOV coverage (`coverlet.MTP`, `coverlet.collector`) are qualified on macOS ARM64; Linux, Windows, F#, and directory-source coverage remain unqualified.

## Known limits

- **Trust model:** Build only trusted projects. MSBuild graph isolation and Bazel sandboxing are distinct; Windows builds and Sync run with caller permissions.
- **Custom build logic:** Custom tasks, analyzers, source generators, and package side effects require explicit `mappings.json` contracts; Build compiler selections do not qualify Pack/Publish.
- **NuGet acquisition:** `msbuild_nuget_update` supports unambiguous root `NuGet.Config` with public HTTPS V3 feeds; authenticated feeds, custom lock paths, and workloads are unqualified.
- **Tree exports & caching:** Tree exports reject project-authored symlinks; HTTP caches lack atomic divergent-writer guarantees; executable-test sharding is unsupported.

## Historical records

| Record | Pinned revision |
| --- | --- |
| Archived `docs/performance.md` & Bazel 9.3.3 / SDK 11.0.100 logs | [`bf9f3fed`](https://github.com/keegan-caruso/msbuild-bazel/blob/bf9f3fed/docs/support.md) · [`performance.md`](https://github.com/keegan-caruso/msbuild-bazel/blob/bf9f3fed/docs/performance.md) |
