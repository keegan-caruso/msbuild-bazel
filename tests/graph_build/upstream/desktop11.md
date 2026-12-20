# Windows x64 desktop source controls

Run the [manual GitHub workflow](../../../.github/workflows/desktop.yml)
from the Actions tab. Select `both`, `winforms` or `wpf`. Each solution uses
a fresh runner with 45 minutes for setup and build. Both use
`windows-2025-vs2026`. WPF selects Visual Studio MSBuild at startup and
WinForms invokes it for AxHosts. The [Windows 2022 control](https://github.com/keegan-caruso/msbuild-bazel/actions/runs/50549608387)
failed SDK resolution with MSBuild 17.14. The SDK requires at least 18.7.
The [control script](desktop.ps1) inventories the Visual Studio components,
checks the pinned SDK and WPF archives, and calls upstream build.cmd.
Missing component IDs are warnings because replacement workloads may be
installed. Check the actual build result.

Download the desktop artifact for each job within seven days. Setup writes
the image and tool inventory. The build writes console output and a binlog.
Completed builds also record exit status and hashes of available binaries.
An interrupted build may leave a partial binlog. Treat logs as public.
Enable `tests` to run the upstream WinForms Primitives, System.Xaml and
WindowsBase suites for the selected frameworks. The [test driver](desktop-tests.ps1)
runs each test assembly with the bootstrapped SDK. A [.NET startup hook](DesktopProbe.cs.txt)
records the loaded product path. The job requires that path to point to
the test-local copy and its SHA-256 to match the corresponding Release
product. Logs, runtime configurations, paths and hashes accompany the build
evidence. The manual workflow runs independently of automatic unit CI.

## Windows Bazel graphs

Enable `graph` to run the [Bazel comparison](desktop-graph.ps1) after
the upstream control. It extracts a fresh archive per graph, selects the
same SDK release candidate via the registered Windows x64 toolchain and
runs Init, Build, a repeat with an execution log and Sync `--check`.
WinForms selects the Forms library and the System.Drawing and
Microsoft.VisualBasic facades through a generated solution list.
It sets `NetFrameworkMinimum` to an empty value so System.Drawing.Common
omits net462. That target otherwise picks installed .NET Framework
reference assemblies during project discovery on Windows.

WPF selects WindowsBase and PresentationBuildTasks separately. It uses the
control's verified Perl installation. In addition to the reference API
exception in the [managed mappings](#managed-probes-on-macos-arm64), it
sets `RunNetFrameworkApiCompat=false`. Otherwise the Windows lock includes
an API validation package absent from offline restore. The upstream
solution builds retain their own settings.
PresentationCore and PresentationFramework are negative probes. They
must stop at the DirectWriteForwarder Visual C++ project during Init.

Each successful build records the generated contract, NuGet locks and
SHA-256 comparison by product path. The check requires each primary
Release DLL and its control. It reports byte differences for review.
Git metadata, configuration and ILAsm can affect those
hashes. The warm execution log covers one local repeat only.

Enable both `tests` and `graph` to run each suite again in a copied
test directory. Only its product DLL is replaced with the Bazel output.
The startup hook verifies the loaded path and bytes. Success, failure
and skip totals must match the upstream control. All other dependencies
remain from the control. This does not qualify a complete desktop runtime.

## Local controls

Use separate clean Windows x64 checkouts with Git long paths enabled and
`core.autocrlf=false`. Budget 80 GiB free for full source, tools, packages,
intermediates and logs as an initial estimate. Measure free space before and
after each run. Avoid simultaneous builds on a four-core host.

| Repository | v11.0.0 commit | Arcade SDK | Entry point |
| --- | --- | --- | --- |
| [WinForms](https://github.com/dotnet/winforms/tree/b49a70610a82133a395227d80efce1ed2c296131) | b49a7061 | 11.0.0-beta.26480.113 | Winforms.sln |
| [WPF](https://github.com/dotnet/wpf/tree/ae7ab9b222d2af2bfb33cef2ee008252b49b5a2f) | ae7ab9b2 | 11.0.0-beta.26461.115 | Microsoft.Dotnet.Wpf.sln |

Both repositories bootstrap SDK `11.0.100-rc.1.26425.128` and use Microsoft.Testing.Platform.
Keep their separate NuGet.config files and dnceng public feeds. Record the
actual SDK, compiler, native tools and resolved package versions. The
[downloaded SDK control](../../fixtures/windows-desktop/README.md) uses the
rules SDK 11.0.100 and Bazel 9.3.3 independently.

Use VS 2026 with MSBuild 18.7 or newer. Install managed desktop, C++,
Windows SDK and ATL. The upstream configurations list SDK 10.0.19041.
The [successful controls](../../../docs/support.md#building-desktop-libraries-from-source)
used a newer image without that component ID.
Check WinForms.vsconfig for CMake and the WinForms developer guide for media
features. WPF's Documentation/wpf.vsconfig includes MFC and C++/CLI. Its
global.json lists Strawberry Perl 5.38.0.1, .NET Framework 4.8 reference
assemblies 0.0.0.1 and D3D redist 1.0.0. These are build prerequisites even
when the applications target modern .NET.

Run each command from the corresponding checkout. Archive the binlogs,
product hashes and test summaries separately. The manual workflow checks the loaded
modules automatically. DrtXaml is a separate integration project outside
the selected .NET 11 unit suites.

```powershell
# WinForms
.\build.cmd -configuration Release -platform x64
# WPF
.\build.cmd -configuration Release -platform x64 -bl
```

WinForms' first root is `src/System.Windows.Forms/System.Windows.Forms.csproj`.
Include the private generator, Accessibility.ilproj, System.Private.Windows.Core
and System.Windows.Forms.Primitives. Track generated interop and resources.
For WPF start under `src/Microsoft.DotNet.Wpf/src` with System.Xaml, WindowsBase,
its reference project, System.Windows.Primitives and PresentationBuildTasks.
WindowsBase generates package XML tables and trace sources. Check generated
XAML and BAML before expanding to PresentationCore and PresentationFramework.
Keep DirectWriteForwarder, WpfGfx, System.Printing, PenImc and native redists
in the inventory. A managed build alone cannot establish desktop runtime parity.

## Managed probes on macOS ARM64

Use one fresh Git archive per row, extracted outside a Git checkout.
The CLI can otherwise embed an unrelated parent repository URL and commit.
These mappings are scoped to the pins above. Review changes to the hashed
MSBuild documents before updating them.

| Mapping to copy as mappings.json | Project relative to the archive |
| --- | --- |
| [WinForms](winforms11.json) | src/System.Windows.Forms/System.Windows.Forms.csproj |
| [WindowsBase](windowsbase11.json) | src/Microsoft.DotNet.Wpf/src/WindowsBase/WindowsBase.csproj |
| [PresentationBuildTasks](presentationbuildtasks11.json) | src/Microsoft.DotNet.Wpf/src/PresentationBuildTasks/PresentationBuildTasks.csproj |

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
