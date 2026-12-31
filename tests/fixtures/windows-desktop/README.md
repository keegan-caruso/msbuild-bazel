# Windows desktop graph fixture

Exercises a downloaded Windows x64 SDK (`dotnet.sdk(..., platforms = ["win-x64"])`) building WPF (`UseWPF`), WinForms (`UseWindowsForms`), and a shared library (`Logic`), including BAML compilation, STA button events, and C#/XAML edit invalidation.

## Run (native Windows x64)

Set `DOTNET_ROOT` to SDK **11.0.101** and run from the rules checkout:

```powershell
$env:RULES_MSBUILD_BAZEL = 'C:\path\to\bazelisk.exe'
$env:BAZEL_SH = 'C:/path/to/git/usr/bin/bash.exe'
& "$env:DOTNET_ROOT/dotnet.exe" run --project tests/graph_build/DesktopQualification -c Release -- windows-desktop C:\fresh-desktop-results
```

Checks control creation and STA event behavior only (excludes interactive rendering, designers, Publish, and filesystem isolation). See [Support and limits](../../../docs/support.md).
