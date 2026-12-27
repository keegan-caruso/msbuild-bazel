# WPF upstream tests on Windows x64

Build the [desktop driver](../../DesktopQualification/README.md) and set `DESKTOP_DOTNET` and `DESKTOP` before running the shell commands.

Use a fresh checkout of [the pinned WPF source](https://github.com/dotnet/wpf/tree/ae7ab9b222d2af2bfb33cef2ee008252b49b5a2f)
for the control. Follow [desktop.sh](../../../desktop/desktop.sh) for the VS 2026
prerequisites, [native tools](../../../desktop/deps.bzl) and a writable x64
11.0.100-rc.1.26425.128 SDK. The upstream build installs
Microsoft.NETCore.App 11.0.0-rc.2.26461.115 for the tests.

Separately [verify the WPF packs](inventory.md#compose-wpf-packs) and keep the
graph workspace. Set `UPSTREAM` to the fresh WPF control checkout, `RULES` to
the rules repository checkout, `BIN` to that producer's Bazel binary output
directory, `HOST` to the writable SDK's `dotnet.exe` and `OUTPUT` to a fresh
short path. Use a fresh `HOOK` directory outside either checkout to build the
probe without the rules repository's `global.json`. Run from Git Bash with
absolute paths, the writable SDK first on `PATH` and the private NuGet and CLI
directories from the control setup. Leave `NetCoreSdkRoot` unset so the SDK
imports its bundled runtime versions.

For VS 2026 Build Tools, use a disposable copy of the installation at
`PRIVATE_VS` (`robocopy /E /XJ`). Set `DRIVER` to the producer's work directory.
The copy needs the [driver's](Build.cs) assembly redirect for the RC SDK's
Microsoft.Deployment.DotNet.Releases v2. Keep the installed VS unchanged.

```sh
set -euo pipefail
bin=MSBuild/Current/Bin/amd64
from="$DRIVER/w/inputs/host/$bin"
to="$PRIVATE_VS/$bin"
cp "$from"/{Microsoft.Deployment.DotNet.Releases,System.Memory}.dll "$to/"
cp "$from/DesktopGraphHost.exe.config" "$to/MSBuild.exe.config"
export VSINSTALLDIR="$(cygpath -aw "$PRIVATE_VS")\\"
export VS180COMNTOOLS="${VSINSTALLDIR}Common7\\Tools\\"
export VCTargetsPath="${VSINSTALLDIR}MSBuild\\Microsoft\\VC\\v180\\"
export _BuildToolPath="$(cygpath -aw "$to/MSBuild.exe")" MSBUILDDISABLENODEREUSE=1
export PATH="$to:$PATH"
cd "$UPSTREAM"
export DOTNET_ROOT="$(cygpath -aw "$(dirname "$HOST")")"
export DOTNET_GLOBAL_INSTALL_DIR="$DOTNET_ROOT" DOTNET_HOST_PATH="$(cygpath -aw "$HOST")"
export DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR="$DOTNET_ROOT" NetCoreRoot="$DOTNET_ROOT\\"
export DOTNET_MSBUILD_SDK_RESOLVER_SDKS_VER=11.0.100-rc.1.26425.128
export MSBuildSDKsPath="$DOTNET_ROOT\\sdk\\$DOTNET_MSBUILD_SDK_RESOLVER_SDKS_VER\\Sdks"
export DOTNET_MSBUILD_SDK_RESOLVER_SDKS_DIR="$MSBuildSDKsPath" MSBuildEnableWorkloadResolver=false
unset NetCoreSdkRoot
./build.cmd -configuration Release -platform x64
mkdir "$HOOK"
cd "$HOOK"
cp "$RULES"/tests/desktop/{Desktop.csproj,Desktop.cs,StartupHook.cs} .
"$HOST" build Desktop.csproj -c Release
cd "$RULES"
"$DESKTOP_DOTNET" "$DESKTOP" wpf-suites "$UPSTREAM/artifacts/bin" "$BIN" "$HOST" "$HOOK/bin/Release/net11.0/Desktop.dll" "$OUTPUT"
```

[Control run 50565416811](https://github.com/keegan-caruso/msbuild-bazel/actions/runs/50565416811)
built all three suites and ran the first two. Each selected test-local DLL
matched its owning project's SHA-256 in the archived products.csv.

| Suite | Managed | Satellites | Native | Passed | Failed | Skipped | Unrun |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| System.Xaml | 1 | 13 | 5 | 2,394 | 0 | 0 | 0 |
| WindowsBase | 7 | 65 | 6 | 21,014 | 0 | 2 | 0 |
| PresentationCore | 6 | 39 | 6 | — | — | — | Entire suite |

The runner copies each test directory twice and verifies its upstream
products. Only the graph copy receives replacements from the runtime pack.
Every replacement must match the pack manifest and graph owner bytes,
including both IJW copies where applicable. The startup hook checks selected
managed loads by path and SHA-256. The suite's own product must load and the
set of selected products loaded must agree across copies. Satellite and
native checks cover staging only.

Both copies run the same test assembly without filters. The runner writes
per-suite logs, load paths and `results.json`. It requires successful exits,
nonzero passes, no failures or unaccounted tests and identical counts.
System.Xaml and WindowsBase must also match the historical counts.
PresentationCore uses its fresh upstream control.

## Noninteractive Windows results

On Windows Server 2025 x64 in Session 0, runner [`d35333eb`](https://github.com/keegan-caruso/msbuild-bazel/commit/d35333eb31ab1facb53b7a1285278eb94e0d2392)
(PR #462) used the runtime pack from the `401be2b3` producer with its native
graph inputs. The pack manifest SHA-256 was `4dbc9f75e89def0982024a397729281df43812744c25a43c473dbfa8660b36eb`.
The upstream build succeeded with the private Build Tools configuration
after retries in the same checkout. Both copies produced these counts.

| Suite | Passed | Failed | Skipped | Unrun | Selected managed DLLs loaded |
| --- | ---: | ---: | ---: | ---: | ---: |
| System.Xaml | 2,394 | 0 | 0 | 0 | 1/1 |
| WindowsBase | 21,014 | 0 | 2 | 0 | 6/7 |
| PresentationCore | 947 | 2 | 29 | 0 | 6/6 |

Test assembly hashes matched within each pair. All 148 selected files
per side matched their owners. Each observed managed load matched its
test-local path and expected SHA-256. All 13 observed hashes differed
between sides. WindowsBase staged UIAutomationTypes without loading it.

Both PresentationCore runs exited 2. The failed tests were
`System.Windows.Media.ColorConverterTests.ConvertFrom_ContextColor_ReturnsExpectedColor`
and `System.Windows.Media.Generated.BrushConverterTests.ConvertFrom_ContextColor_ReturnsExpectedBrush`.
Both data providers require HOMEDRIVE and the Windows RSWOP.icm profile.
The captured results identify the cases without establishing the cause.
The comparison exited 1 with no tests filtered.
