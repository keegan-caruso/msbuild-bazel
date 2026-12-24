# Desktop source controls

Use the [manual workflow](../../../.github/workflows/desktop.yml) with
`framework=both`, `winforms` or `wpf`. Each Windows x64 runner builds the
selected solution with upstream `build.cmd`. The optional `tests` and
`graph` inputs default to false. Download the public logs, binlogs and
hashes within seven days. See [results and limits](../../../docs/support.md#building-desktop-libraries-from-source).

| Repository | v11.0.0 commit | Arcade SDK | Entry point |
| --- | --- | --- | --- |
| [WinForms](https://github.com/dotnet/winforms/tree/b49a70610a82133a395227d80efce1ed2c296131) | b49a7061 | 11.0.0-beta.26480.113 | Winforms.sln |
| [WPF](https://github.com/dotnet/wpf/tree/ae7ab9b222d2af2bfb33cef2ee008252b49b5a2f) | ae7ab9b2 | 11.0.0-beta.26461.115 | Microsoft.Dotnet.Wpf.sln |

Both repositories use SDK `11.0.100-rc.1.26425.128`. Keep the pinned
NuGet.config files and feeds. Use VS 2026 with MSBuild 18.7 or newer,
managed desktop, C++, the Windows SDK, ATL and CMake. WPF also needs MFC
and C++/CLI. Bazel verifies the SDK and WPF prerequisite archives.

## Windows Bazel graphs

On a fresh Windows runner with Git Bash, pinned Bazelisk from
`scripts/setup.sh` and a writable D: drive, run one target per machine.
The [targets](../../desktop/BUILD.bazel) use short paths under D: and
require physical runfiles. The example enables both optional checks.

```sh
export BAZEL_SH='C:/Program Files/Git/usr/bin/bash.exe'
export DESKTOP_GRAPH=true DESKTOP_TESTS=true MSYS2_ARG_CONV_EXCL='//'
bash scripts/bazel.sh --output_base=D:/desktop run --enable_runfiles //tests/desktop:wpf
# For WinForms select //tests/desktop:winforms on a fresh runner.
```

- `graph` runs Init, Build, a warm repeat and Sync `--check` in fresh
  source archives. Review SHA-256 differences in each products.csv.
- `tests` runs the upstream unit suites. With both flags the [verifier](../../desktop/Desktop.cs)
  reruns each suite with only its product DLL replaced, checking the loaded
  path, hash and test totals. Other dependencies come from the control.

WinForms selects the Forms library and Drawing and Visual Basic facades.
An empty `NetFrameworkMinimum` excludes System.Drawing.Common's net462
target, which would use installed reference assemblies. WPF builds
WindowsBase and PresentationBuildTasks using verified Perl. It also sets
`RunNetFrameworkApiCompat=false` so offline restore agrees with the lock.
PresentationCore and PresentationFramework must stop at DirectWriteForwarder.
The upstream solutions retain their original settings.

## Managed probes on macOS ARM64

From the rules checkout run `bash scripts/bazel.sh build //tests/desktop:mappings`.
Copy the selected JSON from `bazel-bin/tests/desktop` to `mappings.json`
in a fresh source archive outside Git. Review the [document hashes](../../desktop/mappings.bzl)
before changing pins.

| Mapping | Project relative to the archive |
| --- | --- |
| System.Windows.Forms.json | src/System.Windows.Forms/System.Windows.Forms.csproj |
| WindowsBase.json | src/Microsoft.DotNet.Wpf/src/WindowsBase/WindowsBase.csproj |
| PresentationBuildTasks.json | src/Microsoft.DotNet.Wpf/src/PresentationBuildTasks/PresentationBuildTasks.csproj |

Keep the original `System.Xaml/Directory.Build.Props` filename. Sync
and GraphBuild resolve MSBuild's `Directory.Build.props` probe to the
authored spelling on case-insensitive volumes.

The WPF mappings use host Perl for generated sources and turn off reference
API validation. The pinned task expects a netcoreapp2.1 tool path while the
package contains net9.0. PresentationBuildTasks selects net11.0 and declares
the XLIFF inputs read by the localization targets.

Copy the [quickstart module](../../../examples/quickstart/MODULE.bazel)
and point the rules override at this checkout. To use the upstream SDK
pin, replace the SDK's `global_json` argument with
`version = "11.0.100-rc.1.26425.128"`. Leave global.json untouched.
Set PROJECT to the selected path and run from the extracted archive.

```sh
bazel run @rules_msbuild//:init -- --project "$PROJECT" --mappings mappings.json
bazel build //:app --jobs=2
bazel run //:sync -- --check
```

For the separate [stable SDK comparison](../../../docs/performance.md#managed-desktop-projects)
use a fresh archive. Set the module's SDK version and only `sdk.version`
in global.json to 11.0.100. Keep the Arcade pins. With ProjectSync built
in Release, set RULES to the absolute rules checkout.

```sh
bash "$RULES/scripts/dotnet.sh" "$RULES/tools/ProjectSync/bin/Release/net11.0/ProjectSync.dll" \
  "$PWD" "$RULES/.tools/dotnet/sdk/11.0.100" --init --project "$PROJECT" --mappings mappings.json
bazel build //:app --jobs=2
bazel build //:app --jobs=2 --execution_log_json_file="$PWD/../warm.json"
bazel run //:sync -- --check
```

For a CLI comparison, copy the sources and generated locks without Bazel
symlinks to a fresh directory outside Git. Use an empty NUGET_PACKAGES and
a local feed containing only the locked archives. With the same SDK,
restore the selected project with `--locked-mode --source "$FEED"` and
build with `--no-restore -m:2`. Pass Release, NuGetAudit=false,
UseSharedCompilation=false and the same mapping properties to both commands.
For Build also pass `"-p:PathMap=$PWD=/_/workspace%2C$DOTNET_ROOT=/_/sdk"`
using physical paths. Compare each DLL under bazel-bin/app.layout with
the corresponding product under artifacts/bin and include culture directories.

## Source-product consumer probe

[winforms_source.py](../winforms_source.py) verifies a reviewed asset manifest and prepares a
standalone Bazel consumer. It selects desktop references through declared
`inputs` and explicit `HintPath` items. A reviewed target replaces same-name SDK facades before
compilation and records compiler paths and digests; the app uses the downloaded CoreCLR
host and app-local Forms products. This is a bounded consumer probe, not a
WindowsDesktop targeting/runtime pack or a replacement for the upstream build.

The manifest has exactly `schemaVersion: 1`, a full `sourceCommit`,
`assemblies` keyed by assembly name, and a `resources` list. Each assembly
has `reference` and `runtime` objects with producer-root-relative `path`
and lowercase `sha256`. Both filenames must equal `<name>.dll`. Select
Accessibility, Microsoft.VisualBasic, Microsoft.VisualBasic.Forms, System.Drawing,
System.Drawing.Common, System.Private.Windows.Core, System.Private.Windows.GdiPlus,
System.Windows.Forms and System.Windows.Forms.Primitives. Add any further
dependencies explicitly, including package-origin DLLs copied by the producer;
`sourceCommit` identifies the producer and does not assert every dependency
was rebuilt. Where a product has no separate reference assembly, select its
runtime DLL for both roles and record that limit.

Each satellite has `path`, `sha256` and a destination such as
`de/System.Windows.Forms.resources.dll`. Include all selected runtime satellites.
Paths cannot escape the producer root or traverse symlinks. The verifier
rejects missing products, changed digests and Windows destination collisions.

Run from this rules checkout with existing trusted Windows x64 producer outputs:

```sh
python3 tests/graph_build/winforms_source.py verify manifest.json PRODUCER_ROOT
python3 tests/graph_build/winforms_source.py prepare manifest.json PRODUCER_ROOT NEW_WORKSPACE
# On native Windows x64, choose a different fresh workspace:
python3 tests/graph_build/winforms_source.py run manifest.json PRODUCER_ROOT NEW_WINDOWS_WORKSPACE
```

`run` requires the pinned native Bazel launcher and Git Bash, as the downloaded
desktop fixture does. It runs Sync, Build, Sync `--check`, STA handle/button
events, and a fresh-process missing-Forms-product negative control. It retains
`selection.json`, `compiler-references.txt`, `loaded.json` and per-command logs. Compiler paths and digests must select every declared source reference. Loaded paths and SHA-256
must match the app-local selection. Removing Forms must fail in the source
guard before loading controls, even if an installed desktop runtime exists.

Portable controls run with
`bash scripts/bazel.sh test //tests/suites:tooling_test_winforms_source`.
They cover manifest/staging failures and compile the real guard with inert
control types to exercise missing, changed and wrong-identity products.
They do not qualify Windows compilation, rendering, reference/runtime pack
composition, full framework tests, resource edits or cache recovery. The real
Windows consumer remains unrun at this checkpoint.
