# WinForms upstream tests on Windows x64

Build the [desktop driver](../DesktopQualification/README.md) and set `DESKTOP_DOTNET` and `DESKTOP` before running the shell commands.

Use two fresh copies of [the pinned WinForms source](desktop11.md). Set
`UPSTREAM` to the control checkout and `HOST` to a writable Windows x64 RC1
SDK's `dotnet.exe`. Use the VS 2026 prerequisites and SDK environment from
[the manual control](../../desktop/desktop.sh). The upstream build installs
`Microsoft.NETCore.App 11.0.0-rtm.26480.113` for the tests.

Run these two projects from the solution in Git Bash. The full solution
also requires BuildAssist to find Visual Studio and Windows Media Player
interop assemblies for unrelated Design tests. That step failed on the
Build Tools VM. This solution filter retains all tests in both chosen suites.

```sh
cd "$UPSTREAM"
cat > WF6.slnf <<'JSON'
{
  "solution": {
    "path": "Winforms.sln",
    "projects": [
      "src\\System.Windows.Forms.Primitives\\tests\\UnitTests\\System.Windows.Forms.Primitives.Tests.csproj",
      "src\\System.Private.Windows.Core\\tests\\System.Private.Windows.Core.Tests\\System.Private.Windows.Core.Tests.csproj"
    ]
  }
}
JSON
./build.cmd -configuration Release -platform x64 -projects WF6.slnf
```

Follow the [Windows source graph setup](winforms-direct.md#run-on-windows-x64)
through Init with the other copy. Use fresh short absolute paths for
`CONSUMER`, `BASE` and `OUTPUT`. Run from Git Bash.

```sh
"$DESKTOP_DOTNET" "$DESKTOP" winforms-direct "$PRODUCER" "$CONSUMER"
cd "$CONSUMER"
"$RULES_MSBUILD_BAZELISK" --output_base="$BASE" build --jobs=2 //:forms_reference_pack //:forms_runtime_pack //:manifest.json //:expected-layouts.json
BIN=$("$RULES_MSBUILD_BAZELISK" --output_base="$BASE" info bazel-bin | tr -d '\r')
cd "$RULES"
bazelisk run //tests/suites:dotnet -- build tests/desktop/Desktop.csproj -c Release
"$DESKTOP_DOTNET" "$DESKTOP" winforms-suites "$UPSTREAM/artifacts/bin" "$BIN" "$HOST" tests/desktop/bin/Release/net11.0/Desktop.dll "$OUTPUT"
```

The runner checks both packs against the graph manifest. It copies
`System.Windows.Forms.Primitives.Tests` and `System.Private.Windows.Core.Tests`
twice each. One copy retains the upstream DLLs. In the other, the runner
replaces the six source products used by Primitives and the Core DLL used
by Core, plus any matching satellites. Both retain upstream test utilities
and package dependencies. The startup hook records product loads. Each pair
must load the suite's product, agree on the set of selected DLLs loaded
and match their expected local paths and SHA-256 hashes.

Inspect `results.json`, `*.loaded` and `*.log`. Counts must match between
copies, with no failures or unrun tests. Missing summaries fail verification.
The [Primitives baseline](https://github.com/keegan-caruso/msbuild-bazel/actions/runs/50565416811)
has 1,323 passes and 22 skips. Core has no historical test total in that run.
All other suites and .NET Framework targets are outside this comparison.

## Noninteractive Windows results

On Windows Server 2025 x64, Session 0, [PR #455](https://github.com/keegan-caruso/msbuild-bazel/commit/6e772ad45d97152768e4be8742eb54d1e42a9ef9)
(measured on pre-integration commit `6a5889d7`) used MSBuild 18.13.2 and SDK
`11.0.100-rc.1.26425.128`. The filtered
control build succeeded with 12 warnings, including NU1903 for the upstream
test dependency System.Text.Json 10.0.10. No test cases were filtered.
The two test DLL hashes matched across each pair.

| .NET 11 suite | Products | Passed | Skipped | Failed | Unrun |
| --- | --- | ---: | ---: | ---: | ---: |
| Primitives | D02 upstream | 1,323 | 22 | 0 | 0 |
| Primitives | Session 0 upstream | 1,320 | 22 | 3 | 0 |
| Primitives | Session 0 graph | 1,320 | 22 | 3 | 0 |
| Core | Session 0 upstream | 872 | 0 | 0 | 0 |
| Core | Session 0 graph | 872 | 0 | 0 | 0 |

Both Primitives runs exited 2 with the same failures. The comparison exited 1.

- `UiaTextProviderTests.UiaTextProvider_SendInput_SendsOneInput` and
  `UiaTextProviderTests.UiaTextProvider_SendKeyboardInputVK_SendsOneInput`
  each received zero inputs instead of one.
- `DeviceContextHdcScopeTests.CreateWithGraphicsBasedOnHdcAppliesRequestedParameters`
  saw a screen clip origin of (0, 0) instead of (−1, −2).

Primitives loaded Forms, Primitives, Drawing.Common, Private.Windows.Core and
Private.Windows.GdiPlus. Accessibility was staged and had no recorded load.
Core loaded Private.Windows.Core. All six observed product loads per side
matched their expected paths and hashes. Every observed graph DLL differed
from its control. This run leaves interactive behavior unverified.

After integration with the shared desktop pack tool, a macOS ARM64 rebuild
changed 16 of 98 pack files. Running the earlier pack tool on the same
rebuilt inputs as the shared tool produced 98 identical files, including
both XML lists. Windows execution covers the earlier tool. The runner now
labels completed runs with test failures `failed` in `results.json`.
The measured revision labeled them `incomplete` and recorded all counts.
