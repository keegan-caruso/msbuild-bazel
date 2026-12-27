# Direct WinForms source layouts

Build the [desktop driver](../DesktopQualification/README.md) and set `DESKTOP_DOTNET` and `DESKTOP` before running the shell commands.

Start with the pinned [WinForms archive, module and mapping](desktop11.md#managed-probes-on-macos-arm64)
and use the following six entries in `Desktop.slnx`. Name the producer
module `winforms_live`, keep its RC1 SDK and register that toolchain. Set
`RULES` to this checkout and `PRODUCER` to the extracted source. Use fresh
absolute paths for `CONSUMER`, `INIT_BASE` and `BASE`. Run from macOS ARM64.

```xml
<Solution>
  <Project Path="src/System.Drawing/src/System.Drawing.Facade.csproj" />
  <Project Path="src/Microsoft.VisualBasic/src/Microsoft.VisualBasic.Facade.csproj" />
  <Project Path="src/System.Windows.Forms/System.Windows.Forms.csproj" />
  <Project Path="src/System.Design/src/System.Design.Facade.csproj" />
  <Project Path="src/System.Drawing.Design/src/System.Drawing.Design.Facade.csproj" />
  <Project Path="src/System.Windows.Forms.Design.Editors/src/System.Windows.Forms.Design.Editors.Facade3x.csproj" />
</Solution>
```

```sh
export USE_BAZEL_VERSION="$(cat "$RULES/.bazelversion")"
cd "$PRODUCER"
bazelisk --output_base="$INIT_BASE" run @rules_msbuild//:init -- --solution Desktop.slnx --mappings mappings.json
"$DESKTOP_DOTNET" "$DESKTOP" winforms-direct "$PRODUCER" "$CONSUMER"
cd "$CONSUMER"
bazelisk --output_base="$BASE" run --jobs=2 //:sync
printf '%s\n' 'load(":graph.generated.bzl", "app_graph")' 'app_graph(name="graph", profile_build=True)' >> BUILD.bazel
bazelisk --output_base="$BASE" build --jobs=2 //:graph //:manifest.json //:expected-layouts.json //:forms_reference_pack //:forms_runtime_pack
bazelisk --output_base="$BASE" run --jobs=2 //:sync -- --check
bazelisk --output_base="$BASE" aquery 'mnemonic("WinFormsSelect|WinFormsLayoutVerify|MSBuildLayout|MSBuildGraph", deps(//:graph))'
"$DESKTOP_DOTNET" "$DESKTOP" winforms-layouts verify bazel-bin/expected-layouts.json bazel-bin/forms_references.layout bazel-bin/forms_runtime.layout
"$DESKTOP_DOTNET" "$DESKTOP" winforms-source verify-references bazel-bin/manifest.json bazel-bin/graph.graph/workspace/bin/Release/net11.0-windows/source.references.txt --asset-prefix assets
```

The setup adds exports to the generated producer BUILD file. The consumer
imports that local module and uses its SDK for both graphs. `WinFormsSelect`
reads the graph workspace, lock, [recipe](winforms-live-products.json) and
eight declared package archives. It verifies the archive hashes and exact
satellite inventory, then emits individual members and manifests. Check
that both layout actions consume verified members and the consumer graph
uses both resulting trees. The [snapshot fixture](winforms-layouts.md) is a
separate control.

## WinForms pack scope

The [transport project](https://github.com/dotnet/winforms/blob/b49a70610a82133a395227d80efce1ed2c296131/pkg/Microsoft.Private.Winforms/Microsoft.Private.Winforms.csproj)
names 13 product projects and five separate analyzer projects. The packs
cover the 13 products, their nine managed package DLLs and 52 satellites.
The selector checks the union of all 13 dependency manifests and rejects
unreviewed managed or native entries. The compiler and app consume the same
verified files as the pack actions. The targeting tree contains
`ref/net11.0` and `data/FrameworkList.xml`. The runtime tree contains
`runtimes/win-x64/lib/net11.0` and `data/RuntimeList.xml`. These are unpacked
WinForms-only trees. No SDK pack installation, WPF, analyzers or signing
is covered.

The pack tool reads PE metadata, checks reference/runtime identities and
requires `ReferenceAssemblyAttribute` on the seven source references selected
by the recipe. All runtime assemblies must be implementations.

| Compiler selection | Reason |
| --- | --- |
| Drawing.Common, Private.Windows.Core, Private.Windows.GdiPlus, Forms, Forms.Design, Forms.Primitives, VisualBasic.Forms | The producer emitted seven reference DLLs under `obj`. |
| Accessibility and the Microsoft.VisualBasic, System.Drawing, System.Design, System.Drawing.Design and System.Windows.Forms.Design.Editors facades | These six projects emitted no separate reference DLLs. Use their implementations. |
| Eight [locked libraries](winforms-live-products.json) | None has a `ref/net11.0` DLL. Use the generic `lib/net11.0` implementation for compilation and the Windows asset when available for execution. |
| System.Diagnostics.EventLog.Messages | Only the managed Windows runtime member exists. Use it for both roles. |

The whole solution includes three non-C#/VB entries. The graph builds
`Accessibility.ilproj` directly. `BuildAssist.msbuildproj` invokes desktop
MSBuild to build the net481 AxHosts test utility. The Polyfills `.shproj`
groups shared items imported by the separate Microsoft.Private.Windows.Core
project. Neither of the latter entries supplies a pack assembly.

To compare with the [Windows control](https://github.com/keegan-caruso/msbuild-bazel/actions/runs/50550157264)
set `PRODUCTS_CSV` to its `products.csv` and run from the consumer.

```sh
"$DESKTOP_DOTNET" "$DESKTOP" winforms-compare "$PRODUCTS_CSV" bazel-bin
```

The comparison verifies each pack's exact files, XML entries and hashes.
It compares runtime bytes against product-owner outputs and the win-x64
ScratchProject package copies. The CSV omits intermediate reference assemblies.
The only control paths under `native/` are three SQL client `sni.dll` files
for WinformsControlsTest, outside the product dependencies.

## Run on Windows x64

Use the same six-entry solution, a fresh source archive, short writable paths,
Git Bash, pinned Bazelisk and a Windows x64 environment that can create
control handles. Set the producer module's SDK platform to `win-x64`, keep
`winforms_live` as the module name and select the RC1 SDK. Set `RULES`,
`PRODUCER` and fresh `INIT_BASE` and `CONSUMER` directories to absolute Windows paths. Run from Git Bash
with `bazelisk.exe` on PATH.

```sh
export BAZEL_SH='C:/Program Files/Git/usr/bin/bash.exe'
export MSYS2_ARG_CONV_EXCL='*'
export RULES_MSBUILD_BAZELISK="$(cygpath -m "$(command -v bazelisk.exe)")"
export USE_BAZEL_VERSION="$(cat "$RULES/.bazelversion")"
cd "$RULES"
bazelisk build //tests/desktop:win_System.Windows.Forms
cat bazel-bin/tests/desktop/win_System.Windows.Forms.json > "$PRODUCER/mappings.json"
cd "$PRODUCER"
"$RULES_MSBUILD_BAZELISK" --output_base="$INIT_BASE" run --jobs=2 @rules_msbuild//:init -- --solution Desktop.slnx --mappings mappings.json
"$DESKTOP_DOTNET" "$DESKTOP" winforms-direct "$PRODUCER" "$CONSUMER" --run
```

The generated app marks System.Drawing and Microsoft.VisualBasic private so
the SDK records the source facades alongside their assembly versions in
`Consumer.deps.json`. Both are implementation references. The default load
context can otherwise choose the copies in CoreCLR.

The command builds both packs and the app, checks the compiler inventory,
runs Sync `--check` and launches `//:app`. It compares each loaded app-local
path and SHA-256 with the selection, verifies STA, form and button handles
and two clicks, then repeats the launch from a disposable graph-output copy.
It removes System.Windows.Forms.dll from that copy
and requires the missing-product guard to fail before the success receipt.
Inspect `selection.json`, `compiler-references.txt`, `loaded.json`,
`receipts.json` and the per-step logs in the consumer directory.

## Measure independent edits on Windows x64

Use the Windows setup above through Init with a disposable producer archive.
Choose a fresh short absolute path for `WORK`, separate from the producer,
then run the following command.

```sh
"$DESKTOP_DOTNET" "$DESKTOP" winforms-edits "$PRODUCER" "$WORK"
```

The driver runs the direct consumer and both copy controls first. It then
creates a second consumer with a form title from `Resources.resx` and the
shared C# project from the downloaded-SDK desktop fixture. The driver
temporarily changes the title, the shared click message and the upstream
`Button.ToString()` label, restoring each file before the next edit. It
launches the app and checks Sync after each build. The framework edit also
runs producer Sync in a separate output base.

Inspect `app/receipts.json` for the initial run, `measurements.json` for the
second consumer and `*.execution.json` for Bazel execution records. Recovery
uses a new output base and the same local disk cache. The command leaves
both workspaces and the cache in place for inspection.
