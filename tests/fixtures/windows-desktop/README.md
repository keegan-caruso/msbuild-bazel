# Windows desktop graph fixture

Tests a downloaded Windows x64 SDK (`platforms = ["win-x64"]`) building WPF, WinForms, and a shared library (`Logic`), verifying BAML compilation, STA button events, and C#/XAML edit invalidation (excludes interactive rendering, designers, Publish, and filesystem isolation).

On native Windows x64 with `DOTNET_ROOT` set to SDK **11.0.101**:

```powershell
$env:RULES_MSBUILD_BAZEL = 'C:\path\to\bazelisk.exe'
$env:BAZEL_SH = 'C:/path/to/git/usr/bin/bash.exe'
& "$env:DOTNET_ROOT/dotnet.exe" run --project tests/graph_build/DesktopQualification -c Release -- windows-desktop C:\fresh-desktop-results
```
