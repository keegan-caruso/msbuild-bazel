# .NET 11 desktop source graphs (experimental)

Experimental Windows x64 builds of pinned `dotnet/winforms` and `dotnet/wpf` sources using Bazel, MSBuild, and C++/CLI helper mappings. Requires Windows Server 2025 x64, VS 2026 Build Tools (MSVC **14.51.36260** x64, VC145 redist **14.52.37025**), Windows 11 SDK + D3D redist, Git Bash (`BAZEL_SH`), SDK **11.0.101** (`DOTNET_ROOT`), and Bazelisk on `PATH`.

## WPF PresentationFramework and runtime graph (C++/CLI)

```powershell
$bazel = (Get-Command bazelisk.exe).Source
& $bazel build //tests/desktop:win_WindowsBase
# 27-project PresentationFramework graph (add --runtime for 91-project runtime graph):
& "$env:DOTNET_ROOT/dotnet.exe" run --file tests/graph_build/upstream/wpf/Build.cs -- D:\w C:\VS $bazel bazel-bin/tests/desktop/win_WindowsBase.json
& "$env:DOTNET_ROOT/dotnet.exe" run --file tests/graph_build/upstream/wpf/Verify.cs -- D:\w
```

[wpf/Build.cs](wpf/Build.cs) verifies pinned WPF/SDK/Perl archives, publishes net472 `PresentationBuildTasks`, builds `DesktopGraphHost`, resolves NuGet packages, and binds MSVC/Windows SDK/IJW tool layouts via `msbuild_tool`.

## Managed desktop probes (macOS ARM64 / Windows x64)

Build mappings with `bazelisk build //tests/desktop:win_System.Windows.Forms` (or `//tests/desktop:win_WindowsBase`), extract the pinned source archive, then run:

```sh
bazel run @rules_msbuild//:init -- --project "$PROJECT" --mappings mappings.json
bazel build //:app --jobs=2
bazel run //:sync -- --check
```

## Pack, consumer, edit, and upstream suite checks

Build the `DesktopQualification` driver ([DesktopQualification/README.md](../DesktopQualification/README.md)) and run against fresh Windows x64 directories outside Git:

- **WinForms:** `winforms-direct`, `winforms-live-products`, `winforms-source`, `winforms-layouts`, `winforms-compare`, `winforms-edits`, `winforms-suites` (use [tests/desktop/Desktop.slnx](../../desktop/Desktop.slnx) so MSBuild selects Release for design facades and dependencies).
- **WPF** (requires the 91-project runtime graph): `wpf-inventory`, `wpf-consumer`, `wpf-edits`, `wpf-suites`.

Historical pin tables and RC1 logs live at [`bf9f3fed`](https://github.com/keegan-caruso/msbuild-bazel/blob/bf9f3fed/tests/graph_build/upstream/desktop11.md).
