# Desktop source controls

Use the [manual workflow](../../../.github/workflows/desktop.yml) with
`framework=both`, `winforms` or `wpf`. Each Windows x64 runner builds the
selected solution with upstream `build.cmd`. The optional `tests` and
`graph` inputs default to false. Download the public logs, binlogs and
hashes within seven days.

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
