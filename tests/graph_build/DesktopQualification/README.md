# Desktop qualification

Use `bazelisk test //tests/suites:desktop_qualification` for the portable
selection, layout, metadata, startup guard and comparison tests. These use
synthetic products and inert UI types. Native x64 Windows is required to
exercise STA events, rendering, edit recovery and the upstream suites.

## Build the driver

Run from the rules checkout before entering a producer directory or switching
to the upstream RC1 SDK environment. Set `RULES` to the absolute checkout path.
On macOS ARM64, use the repository's [standalone SDK](../../../CONTRIBUTING.md#standalone-tools).

```sh
export RULES_MSBUILD_DOTNET_ROOT="$(bazelisk run //tests/suites:dotnet -- --print-sdk-root)"
```

On Windows x64 set `RULES_MSBUILD_DOTNET_ROOT` to an SDK 11.0.100 directory.
In Git Bash use absolute Windows paths with forward slashes. From either shell:

```sh
DESKTOP_DOTNET="$RULES_MSBUILD_DOTNET_ROOT/dotnet"
if [ -f "$DESKTOP_DOTNET.exe" ]; then DESKTOP_DOTNET="$DESKTOP_DOTNET.exe"; fi
"$DESKTOP_DOTNET" build tests/graph_build/DesktopQualification -c Release
DESKTOP="$RULES/tests/graph_build/DesktopQualification/bin/Release/net11.0/DesktopQualification.dll"
"$DESKTOP_DOTNET" "$DESKTOP" self-test
```

## Commands

Use the instructions for the desired boundary. The direct and combined
consumers add exports to an extracted WinForms source tree. The edit runs
temporarily change one reviewed source location at a time. Use disposable
producer archives and fresh output paths.

| Probe | Commands |
| --- | --- |
| [Downloaded SDK](../../fixtures/windows-desktop/README.md) | `windows-desktop` |
| [WinForms source products](../upstream/winforms-live.md) and [snapshot layouts](../upstream/winforms-layouts.md) | `winforms-live-products`, `winforms-source`, `winforms-layouts` |
| [Direct WinForms graph](../upstream/winforms-direct.md) | `winforms-direct`, `winforms-compare`, `winforms-edits` |
| [WPF inventory and consumers](../upstream/wpf/inventory.md) | `wpf-inventory`, `wpf-consumer`, `wpf-edits` |
| [WinForms](../upstream/winforms-suites.md) and [WPF](../upstream/wpf/suites.md) upstream comparisons | `winforms-suites`, `wpf-suites` |

For an existing snapshot, `winforms-source verify MANIFEST PRODUCTS` checks
every source asset before staging. `winforms-source prepare MANIFEST PRODUCTS
NEW_DIR` creates a disposable workspace. Use `run` in place of `prepare` on
native Windows x64 for the build, launch and missing-product control.
