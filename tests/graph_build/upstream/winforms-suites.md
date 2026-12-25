# WinForms upstream tests on Windows x64

Use two fresh copies of [the pinned WinForms source](desktop11.md). For the
control, use the VS 2026 prerequisites and run `build.cmd -configuration Release -platform x64`
as in [the manual control](../../desktop/desktop.sh). Keep the writable RC1 SDK
with the installed `Microsoft.NETCore.App 11.0.0-rtm.26480.113` test runtime.
Set `UPSTREAM` to the control checkout and `HOST` to that SDK's `dotnet.exe`.

Follow the [Windows source graph setup](winforms-direct.md#run-on-windows-x64)
through Init with the other copy. Use fresh short absolute paths for
`CONSUMER`, `BASE` and `OUTPUT`. Run from Git Bash.

```sh
python "$RULES/tests/graph_build/winforms_direct.py" "$PRODUCER" "$CONSUMER"
cd "$CONSUMER"
"$RULES_MSBUILD_BAZELISK" --output_base="$BASE" build --jobs=2 //:forms_reference_pack //:forms_runtime_pack //:manifest.json //:expected-layouts.json
BIN=$("$RULES_MSBUILD_BAZELISK" --output_base="$BASE" info bazel-bin | tr -d '\r')
cd "$RULES"
bash scripts/dotnet.sh build tests/desktop/Desktop.csproj -c Release
python tests/graph_build/winforms_suites.py "$UPSTREAM/artifacts/bin" "$BIN" "$HOST" tests/desktop/bin/Release/net11.0/Desktop.dll "$OUTPUT"
```

The runner checks both packs against the graph manifest. It copies
`System.Windows.Forms.Primitives.Tests` and `System.Private.Windows.Core.Tests`
twice each. One copy retains the upstream DLLs. In the other, the runner
replaces the six source products used by Primitives and the Core DLL used
by Core, plus any matching satellites. Both retain upstream test utilities
and package dependencies. The startup hook records product loads. Each pair
must load the suite's product, agree on the set of selected DLLs loaded
and match their expected local paths and SHA-256 hashes.

Inspect `results.json`, `*.loaded` and `*.log`. Times include test process startup and execution. Counts must match between
copies, with no failures or unrun tests. Missing summaries fail verification.
The [Primitives baseline](https://github.com/keegan-caruso/msbuild-bazel/actions/runs/50565416811)
has 1,323 passes and 22 skips. Core has no historical test total in that run.
All other suites and .NET Framework targets are outside this comparison.
