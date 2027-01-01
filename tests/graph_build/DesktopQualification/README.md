# Desktop qualification

Portable synthetic checks run via `bazelisk test //tests/suites:desktop_qualification`. Native Windows x64 is required for STA events, rendering, edit recovery, and upstream suites.

```sh
export RULES_MSBUILD_DOTNET_ROOT="$(bazelisk run //tests/suites:dotnet -- --print-sdk-root)" # or SDK 11.0.101 on Windows x64
"$RULES_MSBUILD_DOTNET_ROOT/dotnet" build tests/graph_build/DesktopQualification -c Release
"$RULES_MSBUILD_DOTNET_ROOT/dotnet" tests/graph_build/DesktopQualification/bin/Release/net11.0/DesktopQualification.dll self-test
```

Subcommands:
- `windows-desktop` — [downloaded SDK fixture](../../fixtures/windows-desktop/README.md)
- `winforms-*` / `wpf-*` — [experimental .NET 11 WinForms & WPF source graphs](../upstream/desktop11.md)
