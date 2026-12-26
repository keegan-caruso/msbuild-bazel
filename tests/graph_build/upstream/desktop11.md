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
The managed-only control checks that PresentationCore and PresentationFramework
stop at DirectWriteForwarder when VC inputs are absent.
The upstream solutions retain their original settings.

## PresentationFramework with C++/CLI

Use Windows x64, the VS 2026 prerequisites above, Git Bash, Bazelisk,
SDK 11.0.100 and a short, unused work directory. Keep Windows SDK
10.0.26100.0 under `%ProgramFiles(x86)%\Windows Kits\10` and .NET Framework
4.x targets under `%WINDIR%\Microsoft.NET\Framework\v4.0.30319`.

The PresentationFramework and runtime graphs use
`VC\Tools\MSVC\14.51.36231` under the supplied VS root.
Include the x64 tools, C++/CLI, ATL, MFC, CRT sources and both Desktop and
Store CRT libraries. Check the file versions in `bin\Hostx64\x64` even if
the folder name matches. The 14.51 x64 tools in the
[VS 2026 18.11.1 release](https://learn.microsoft.com/en-us/visualstudio/releases/2026/release-history)
include `cl.exe` and `c2.dll` 19.51.36260.0 and `link.exe` 14.51.36260.0.
The driver rejects other versions before restoring packages.
The driver sets `VCToolsVersion` and writes the default toolset marker
only in its private VS copy. Leave the installed VS default unchanged.

From the rules checkout in PowerShell, set `DOTNET_ROOT` to the SDK root and
`BAZEL_SH` to Git's bash.exe. Adjust the VS installation and Bazelisk paths.

```powershell
$bazel = (Resolve-Path .tools/bin/bazelisk.exe).Path
& $bazel build //tests/desktop:win_WindowsBase
& "$env:DOTNET_ROOT/dotnet.exe" run --file tests/graph_build/upstream/wpf/Build.cs -- D:\w C:\VS $bazel bazel-bin/tests/desktop/win_WindowsBase.json
```

The [driver](wpf/Build.cs) verifies the WPF, RC SDK and Perl archives.
Before the graph build it publishes net472 PresentationBuildTasks from
a second extraction, builds the desktop host and resolves NuGet archives.
These steps need network access. The private host carries its own resolver
configuration and the RC SDK's Microsoft.Deployment.DotNet.Releases.dll.
The graph uses these tools through `DesktopGraphHost` and `PbtDir`. The
[additional mappings](wpf/native.json) pin the VC and WPF imports.
Inspect the generated `w/BUILD.bazel`, `w/graph.generated.json` and
`execution.json` under the work directory.

The graph reports hashes for DirectWriteForwarder, PresentationCore and
PresentationFramework from their own `artifacts/bin/<project>/x64/Release`
directories. Keep the temporary assemblies under
`src/Microsoft.DotNet.Wpf/cycle-breakers` out of runtime layouts. Their
DLL names overlap the real products. Resolve the following projects
relative to `src/Microsoft.DotNet.Wpf/src`.

| Bootstrap input | Runtime producer | In this build |
| --- | --- | --- |
| PresentationFramework cycle projects used by ReachFramework and reference projects | `PresentationFramework/PresentationFramework.csproj` | Yes |
| ReachFramework API cycle projects | `ReachFramework/ReachFramework.csproj` | Yes |
| PresentationUI-PresentationFramework-impl-cycle | `PresentationUI/PresentationUI.csproj` | No, requires System.Printing |
| System.Printing API cycle and `System.Printing/ref/System.Printing-ref.csproj` | `System.Printing/System.Printing.vcxproj` | No |

The private WinForms package supplies compile references including
Accessibility and System.Private.Windows.Core. Use the source-built
WinForms runtime for app qualification. The SDK IJW host is a native
runtime dependency. The net472 markup tasks are build tools.

### Check generated sources and markup

Run [the verifier](wpf/Verify.cs) after the build, using the same work
directory. The graph retains intermediate files for this check.

```powershell
& "$env:DOTNET_ROOT/dotnet.exe" run --file tests/graph_build/upstream/wpf/Verify.cs -- D:\w
```

The verifier supports both the 27-project and 91-project (`--runtime`)
graphs and checks the three generated string accessors and the
WindowsBase XML table. For each generated file, it reassembles logical
MSF 7.00 streams from the Windows PDB and looks for the filename and
SHA-256 separately. Only the portable PDB check associates a checksum
with a specific document record. It exercises XML lookups and System.Xaml
namespace declarations, checks embedded strings against the declared RESX
files and compares the fonts, color profile and cursor resources byte for
byte.

The 27 projects have no XAML pages. A separate probe passes two versions
of [MainWindow.xaml](../../fixtures/windows-desktop/WpfApp/MainWindow.xaml)
through the source-built net472 tasks with the graph's WPF references.
It checks the loaded task path, generated fields and event hookup, and
the BAML bytes in `Probe.g.resources`. This exercises markup compilation
without running a window or measuring Bazel invalidation.

## WPF runtime graph

Use the [PresentationFramework prerequisites](#presentationframework-with-ccli)
and a fresh work directory. Install the Windows SDK D3D redistributable.
The runtime graph also requires
`VC\Redist\MSVC\14.52.37025\x64\Microsoft.VC145.CRT\vcruntime140.dll`
under the VS root. The runtime graph pins this copy independently of the
14.51 compiler. Run from the rules checkout with the same SDK,
Bazelisk and WindowsBase mapping. Set `$products` to the pinned
[control CSV](wpf/inventory.md).

```powershell
& "$env:DOTNET_ROOT/dotnet.exe" run --file tests/graph_build/upstream/wpf/Build.cs -- D:\r C:\VS $bazel bazel-bin/tests/desktop/win_WindowsBase.json --runtime
$graph = Get-Item D:\r\o\execroot\_main\bazel-out\*\bin\graph.graph
python tests/graph_build/wpf_inventory.py $products D:\r\w --workspace "$graph\workspace"
```

[Runtime preparation](wpf/Runtime.cs) adds a NoTargets entry for
34 shipping projects. The graph includes both C++/CLI libraries,
WpfGfx, PenImc and the three redistributable projects. The new
Directory.Build.targets under src/Microsoft.DotNet.Wpf imports the
original targets. It selects helper-only restore for native libraries,
spells the TabLib project directory as archived and resolves the
missing bilinearspan project to its package reference before static
graph evaluation. Upstream normally substitutes the package at target
time. The driver leaves existing project files unchanged.

Arcade requires a source-control initialization target for native
version resources. The two C++/CLI projects supply their own. For the
native projects the driver imports a target that sets SourceRevisionId
to the commit of the verified archive. There is no Git metadata in
the archive. The input list includes PenIMC.manifest and both WPF tracing
binaries for the resource compiler and the 14 linked images used by
PresentationUI Documents.resx.

WpfGfx normally runs four generators even during restore. Its generated
Directory.Build.targets imports an override only during native restore
(`_BazelCppRestore=true`). The fresh Build runs the original targets for
processed includes, WPP traces and compiled shaders. This preserves the
empty output directory check between restore and compilation.

The Windows SDK binding supplies FXC, TraceWPP, MIDL and D3DCompiler.
The VS layout supplies the compiler, libraries and VC runtime. The
driver compares both redistributable DLLs and `Ijwhost.dll` with their
declared inputs and PresentationNative with the DncEng transport package. Use the
[inventory comparison](wpf/inventory.md) to check the managed,
native and localized outputs. The workspace also contains bootstrap
and reference assemblies. Select runtime products by their owning project.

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
in Release, set RULES to the absolute rules checkout and install the host SDK
with `bash "$RULES/scripts/setup.sh" --with-dotnet`.

```sh
"$RULES/.tools/dotnet/dotnet" "$RULES/tools/ProjectSync/bin/Release/net11.0/ProjectSync.dll" \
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

[winforms_inventory.py](../winforms_inventory.py) derives a manifest from the
pinned .NET 11 Windows CSV. It uses source-owned Release/net11.0 outputs and
[exact dependency paths](winforms-consumer.json); duplicate paths and contradictory
source copies fail. Selection JSON has `references` (source name to exact path)
and `dependencies` (name to `{reference, runtime}` paths). A null reference uses
the implementation only with explicit fallback permission. Inventory paths
do not establish binary origin or complete dependency closure. The checked
selection uses upstream app copies for dependencies; another producer needs
reviewed paths for its own dependency outputs.

```sh
python3 tests/graph_build/winforms_inventory.py products.csv tests/graph_build/upstream/winforms-consumer.json NEW_SELECTION --inventory-root D:/d11/src --allow-implementation-references
python3 tests/graph_build/winforms_source.py verify NEW_SELECTION/manifest.json PRODUCER_ROOT
# Native Windows x64, pinned Bazel launcher and Git Bash:
python3 tests/graph_build/winforms_source.py run NEW_SELECTION/manifest.json PRODUCER_ROOT NEW_WORKSPACE
```

The historical 5,375-path inventory selects nine source products, seven dependency
copies and 39 satellites; all nine source references use implementation fallback.
Live files must still pass `verify`.
[winforms_source.py](../winforms_source.py) stages declared inputs, replaces
same-name SDK compiler facades, checks compiler and loaded-runtime paths/digests,
runs STA events, and rejects a removed Forms DLL before loading controls. It uses
downloaded CoreCLR with app-local products, not a complete WindowsDesktop pack.
The upstream-product Windows run remains unqualified. Portable inventory, staging
and managed guard controls run with
`bash scripts/bazel.sh test //tests/suites:tooling_test_winforms_{inventory,source}`.

For live macOS-produced DLLs and actual reference outputs, use the
[portable source consumer](winforms-live.md) and its reviewed live recipe.
