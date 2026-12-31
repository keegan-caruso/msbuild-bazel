# Desktop qualification

Portable synthetic checks run via `bazelisk test //tests/suites:desktop_qualification`. Native Windows x64 is required for STA events, rendering, edit recovery, and upstream suites.

## Build the driver

```sh
# macOS ARM64 (or set RULES_MSBUILD_DOTNET_ROOT to SDK 11.0.101 on Windows x64):
export RULES_MSBUILD_DOTNET_ROOT="$(bazelisk run //tests/suites:dotnet -- --print-sdk-root)"
DESKTOP_DOTNET="$RULES_MSBUILD_DOTNET_ROOT/dotnet"
[ -f "$DESKTOP_DOTNET.exe" ] && DESKTOP_DOTNET="$DESKTOP_DOTNET.exe"
"$DESKTOP_DOTNET" build tests/graph_build/DesktopQualification -c Release
DESKTOP="$PWD/tests/graph_build/DesktopQualification/bin/Release/net11.0/DesktopQualification.dll"
"$DESKTOP_DOTNET" "$DESKTOP" self-test
```

## Subcommands

| Probe | Commands |
| --- | --- |
| [Downloaded SDK fixture](../../fixtures/windows-desktop/README.md) | `windows-desktop` |
| [WinForms source & suites](../upstream/winforms.md) | `winforms-live-products`, `winforms-source`, `winforms-layouts`, `winforms-direct`, `winforms-compare`, `winforms-edits`, `winforms-suites` |
| [WPF source & suites](../upstream/wpf.md) | `wpf-inventory`, `wpf-consumer`, `wpf-edits`, `wpf-suites` |
