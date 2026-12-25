# WPF upstream tests on Windows x64

Use a fresh checkout of [the pinned WPF source](https://github.com/dotnet/wpf/tree/ae7ab9b222d2af2bfb33cef2ee008252b49b5a2f)
for the control. Follow [desktop.sh](../../../desktop/desktop.sh) for the VS 2026
prerequisites, [native tools](../../../desktop/deps.bzl) and a writable x64
11.0.100-rc.1.26425.128 SDK. The upstream build installs
Microsoft.NETCore.App 11.0.0-rc.2.26461.115 for the tests.

Separately [verify the WPF packs](inventory.md#compose-wpf-packs) and keep the
graph workspace. Set `BIN` to that producer's Bazel binary output directory,
`HOST` to the writable SDK's dotnet.exe and `OUTPUT` to a fresh short path.
Run from Git Bash with absolute paths.

```sh
cd "$UPSTREAM"
./build.cmd -configuration Release -platform x64
cd "$RULES"
bash scripts/dotnet.sh build tests/desktop/Desktop.csproj -c Release
python tests/graph_build/wpf_suites.py "$UPSTREAM/artifacts/bin" "$BIN" "$HOST" tests/desktop/bin/Release/net11.0/Desktop.dll "$OUTPUT"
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
