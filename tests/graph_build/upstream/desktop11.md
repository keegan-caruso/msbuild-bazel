# .NET 11 desktop source graphs (experimental)

Experimental Windows x64 builds of pinned `dotnet/winforms` and `dotnet/wpf` sources using Bazel, MSBuild, and C++/CLI helper mappings. See [winforms.md](winforms.md) and [wpf.md](wpf.md) for pack, consumer, and suite commands.

## Prerequisites (Windows Server 2025 x64)

- Visual Studio 2026 Build Tools with MSVC **14.51.36260** (x64), VC145 redistributable **14.52.37025**, Windows 11 SDK + D3D redistributable, and Git Bash (`BAZEL_SH`).
- SDK **11.0.101** (`DOTNET_ROOT`) and Bazelisk on `PATH`.

## WPF PresentationFramework and runtime graph (C++/CLI)

```powershell
$bazel = (Get-Command bazelisk.exe).Source
& $bazel build //tests/desktop:win_WindowsBase

# 27-project PresentationFramework graph:
& "$env:DOTNET_ROOT/dotnet.exe" run --file tests/graph_build/upstream/wpf/Build.cs -- D:\w C:\VS $bazel bazel-bin/tests/desktop/win_WindowsBase.json

# Verify generated C# sources, PDB streams, and markup:
& "$env:DOTNET_ROOT/dotnet.exe" run --file tests/graph_build/upstream/wpf/Verify.cs -- D:\w

# 91-project WPF runtime graph:
& "$env:DOTNET_ROOT/dotnet.exe" run --file tests/graph_build/upstream/wpf/Build.cs -- D:\r C:\VS $bazel bazel-bin/tests/desktop/win_WindowsBase.json --runtime
```

[wpf/Build.cs](wpf/Build.cs) verifies pinned WPF/SDK/Perl archives, publishes net472 `PresentationBuildTasks`, builds `DesktopGraphHost`, resolves NuGet packages, and binds MSVC/Windows SDK/IJW tool layouts via `msbuild_tool`.

## Managed desktop probes (macOS ARM64 / Windows x64)

Generate mappings with `bazelisk build //tests/desktop:win_System.Windows.Forms` (or `//tests/desktop:win_WindowsBase`), extract the pinned source archive, then run:

```sh
bazel run @rules_msbuild//:init -- --project "$PROJECT" --mappings mappings.json
bazel build //:app --jobs=2
bazel run //:sync -- --check
```

Detailed historical pin tables and RC1 logs are preserved at [`bf9f3fed`](https://github.com/keegan-caruso/msbuild-bazel/blob/bf9f3fed/tests/graph_build/upstream/desktop11.md).
