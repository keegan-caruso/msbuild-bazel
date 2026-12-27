# WPF DLL comparison

Build the [desktop driver](../../DesktopQualification/README.md) and set `DESKTOP_DOTNET` and `DESKTOP` before running the shell commands.

Use the original `products.csv` from [Windows x64 run 50550024587](https://github.com/keegan-caruso/msbuild-bazel/actions/runs/50550024587) and the [pinned WPF checkout](https://github.com/dotnet/wpf/tree/ae7ab9b222d2af2bfb33cef2ee008252b49b5a2f). The probe checks both the CSV and [ShippingProjects.props](https://github.com/dotnet/wpf/blob/ae7ab9b222d2af2bfb33cef2ee008252b49b5a2f/eng/WpfArcadeSdk/tools/ShippingProjects.props) by SHA-256.

```sh
"$DESKTOP_DOTNET" "$DESKTOP" wpf-inventory "$PRODUCTS_CSV" "$WPF_SOURCE" > control.json
```

Of 1,784 CSV rows, 228 owner paths map to 227 distinct DLLs. The two C++/CLI projects copied identical IJW hosts. Excluded rows include test dependencies, PresentationBuildTasks and all eight cycle breakers. A cycle breaker can have the same filename as a shipping DLL.

| WPF selection | DLLs | Control origin |
| --- | ---: | --- |
| Managed | 29 | Source projects including DirectWriteForwarder and System.Printing (C++/CLI) |
| Satellites | 169 | 13 source owners with 13 cultures each |
| References | 23 | Handcrafted reference projects, including `Fluent.dll` |
| Native builds | 2 | PenImc and wpfgfx. The latter links `bilinearspan.lib` from the DncEng package |
| Native package copies | 2 | PresentationNative from `runtime.win-x64.Microsoft.DotNet.Wpf.DncEng` 11.0.0-preview.2.26270.1 and Ijwhost from `Microsoft.NETCore.App.Host.win-x64` 11.0.0-rc.2.26461.115 |
| Redistributables | 2 | Installed Windows Kits 10 D3DCompiler_47 and MSVC 14.52.37025 VC145.CRT vcruntime140 |

These origins describe the control binlog. The [runtime graph](../desktop11.md#wpf-runtime-graph)
keeps the same VC145.CRT redistributable while building native code with
the [14.51 toolset](../desktop11.md#presentationframework-with-ccli).
It selects IJW 11.0.0-rc.1.26425.128. The x64 DLL in the archived Windows
SDK D3D redist ZIP differs from the control DLL by SHA-256.

To compare candidate DLLs, add any of the following options. Use dedicated WPF directories.

- `--workspace "$GRAPH/workspace"` checks runtime owners at their original paths under `artifacts/bin`, including both IJW copies.
- `--runtime "$RUNTIME/runtimes/win-x64"` checks `native` and `lib/net11.0`. With `--workspace`, every runtime DLL must match its source or redist project output.
- `--references "$REF/ref/net11.0"` checks the handcrafted reference inventory.

Missing files, unexpected layout DLLs and known control cycle hashes fail. SHA-256 differences from the historical control are reported separately. Synthetic layouts exercised all three options, including rejection of an extra DLL and a mismatched IJW copy. This checks DLL inventories only. It does not establish producer provenance for arbitrary bytes, verify assembly metadata or qualify Windows execution.

## Compose WPF packs

The [selection](../../../desktop/packs/wpf.json) records the 23 handcrafted
reference owners, 29 managed runtime owners, 13 localized owners, 13 cultures,
six native files and eight excluded cycle breakers. Check it against the
original control from the rules checkout.

```sh
"$DESKTOP_DOTNET" "$DESKTOP" wpf-inventory "$PRODUCTS_CSV" "$WPF_SOURCE" \
  --check-contract tests/desktop/packs/wpf.json > control.json
```

The [runtime driver](../desktop11.md#wpf-runtime-graph) declares
`wpf_pack_targets(name="wpf", graph=":graph")` in the producer module.
Continue from the same PowerShell session with the same output base,
VS location, Bazelisk and pinned CSV. This separate build keeps the
source workspace available for comparison.

```powershell
$env:USE_BAZEL_VERSION = (Get-Content .bazelversion -Raw).Trim()
$env:BAZEL_VC = 'C:\VS\VC'
Push-Location D:\r\w
try {
    & $bazel --ignore_all_rc_files --batch --output_user_root=D:\r\b --output_base=D:\r\o build //:wpf_packs //:graph --distdir=D:\r --jobs=2 --output_groups=+workspace,+diagnostics,+intermediates --action_env=RULES_MSBUILD_GRAPH_SINGLE_NODE=1 --symlink_prefix=/
    if ($LASTEXITCODE) { throw 'WPF pack build failed' }
} finally { Pop-Location }
$bin = (Get-Item D:\r\o\execroot\_main\bazel-out\*\bin\graph.graph).Parent.FullName
& "$env:DOTNET_ROOT/dotnet.exe" run --project tests/graph_build/DesktopQualification -c Release -- wpf-inventory $products D:\r\w --check-contract tests/desktop/packs/wpf.json --packs $bin
```

The full graph supplies handcrafted references at
`<owner>-ref/x64/Release/net11.0`. The control and the standalone reference
graph omit the `x64` directory. The pack tool selects only the full graph
paths. The PresentationFramework-only graph lacks several owners.

The public labels `//:wpf_reference_pack` and
`//:wpf_runtime_pack` each expose one directory for graph inputs.
`//:wpf_manifest` supplies the relative pack path, graph owners and SHA-256
for every DLL.

The verifier compares both trees with the control inventory, XML file
lists, owner receipt and graph bytes, including both IJW host copies.
It reports historical hash matches separately. The targeting tree places
DLLs under `ref/net11.0`. The runtime tree uses `runtimes/win-x64/lib/net11.0`
and `runtimes/win-x64/native`. Neither installs a WindowsDesktop SDK pack.

### Reference identities

The pack action reads PE metadata, checks assembly names, versions, tokens
and cultures, and rejects known or locally built cycle-breaker bytes.
All reference DLLs come from `-ref` owners. The app should bind matching
identities such as WindowsBase, PresentationCore, PresentationFramework
and System.Xaml. Preserve these upstream exceptions when inspecting the
complete inventory.

- System.Printing-ref omits `AttributesForReferenceAssemblies.cs`. It produces
  pure IL, while System.Printing and DirectWriteForwarder ship mixed-mode x64
  implementations. The other 22 contracts require `ReferenceAssemblyAttribute`.
- PresentationFramework.Fluent-ref produces `Fluent.dll`. Its runtime owner
  produces `PresentationFramework.Fluent.dll`.
- [ShippingProjects.props](https://github.com/dotnet/wpf/blob/ae7ab9b222d2af2bfb33cef2ee008252b49b5a2f/eng/WpfArcadeSdk/tools/ShippingProjects.props)
  lists PresentationUI for the MicrosoftShared key and omits PresentationUI-ref.
  The tool requires the exact runtime token `31bf3856ad364e35` and ECMA
  reference token `b77a5c561934e089`.

### Build only the handcrafted references

On macOS ARM64 use a fresh [pinned WPF source archive and RC1 module](../desktop11.md#managed-probes-on-macos-arm64)
with the WindowsBase mapping. Set `RULES` to the rules checkout and
`WPF_SOURCE` to the extracted archive. Leave the original project files intact.

```sh
cd "$WPF_SOURCE"
python3 - "$RULES/tests/desktop/packs/wpf.json" <<'PY'
from pathlib import Path
import json, sys, xml.etree.ElementTree as ET
solution = ET.Element("Solution")
for name in json.loads(Path(sys.argv[1]).read_text())["references"]:
    project, = Path("src").rglob(name + "-ref.csproj")
    ET.SubElement(solution, "Project", Path=project.as_posix())
with Path("References.slnx").open("xb") as output:
    ET.ElementTree(solution).write(output)
PY
export USE_BAZEL_VERSION="$(cat "$RULES/.bazelversion")"
bazelisk run @rules_msbuild//:init -- --solution References.slnx --mappings mappings.json
bazelisk build --jobs=2 //:graph
bazelisk run --jobs=2 //:sync -- --check
mkdir selected-refs
cp bazel-bin/graph.graph/workspace/artifacts/bin/*-ref/Release/net11.0/*.dll selected-refs/
"$DESKTOP_DOTNET" "$DESKTOP" wpf-inventory "$PRODUCTS_CSV" "$WPF_SOURCE" --references selected-refs
```

## Build and run a WPF consumer

The [consumer driver](../../DesktopQualification/Consumer.cs) needs the full source graph in a
separate `wpf_graph` module with its `nuget.lock.json`, `packages` inventory,
registered RC1 SDK and `wpf_pack_targets` above. The runtime driver
exposes the package inventory as `@wpf_graph//:wpf_packages`.

Run from the rules checkout on native Windows x64 with the producer's
VS and Git Bash settings, and `RULES_MSBUILD_BAZELISK` pointing to pinned
Bazelisk. Set `PRODUCER` to the prepared module and `WORK` to a fresh short
absolute path outside it. The command imports the producer as a Bazel
dependency, which can cause a full rebuild.

```sh
"$DESKTOP_DOTNET" "$DESKTOP" wpf-consumer "$PRODUCER" "$WORK"
```

Both modes require the producer lock and exported package inventory to include
the [pinned dependencies](https://github.com/dotnet/wpf/blob/ae7ab9b222d2af2bfb33cef2ee008252b49b5a2f/eng/Version.Details.props)
at `11.0.0-rc.2.26461.115`. These are Microsoft.Private.Winforms (Accessibility),
System.Configuration.ConfigurationManager, System.Diagnostics.EventLog,
System.Drawing.Common, System.Formats.Nrbf, System.IO.Packaging,
System.Security.Cryptography.Xml, System.Security.Permissions and
System.Windows.Extensions. The handcrafted reference graph alone lacks
System.Formats.Nrbf. The full graph obtains it through PresentationCore and
PresentationFramework.

Use `--build-only` to stop after compiler, runtime file, BAML and Sync checks.
The driver copies the [shared library and XAML fixture](../../../fixtures/windows-desktop/WpfApp)
and adds a solid color swatch. The app uses SDK markup tasks, an explicit
Microsoft.NETCore.App reference, seven WPF reference DLLs and the producer's
locked supporting libraries. It disables implicit framework references and
targeting-pack downloads. After compilation it removes transitive WPF
copies from the SDK reference lists and registers all 29 implementation
DLLs in the app's runtime dependencies. DirectWriteForwarder and the
other 21 runtime-only dependencies need host bindings even though the
compiler does not reference them. Staging files alone left the host
unable to load DirectWriteForwarder on Windows.

The driver requires one app-local entry in `WpfApp.deps.json` for each
managed product. It rejects duplicate and package-based alternatives
and checks all 204 staged DLL hashes against the producer manifest.

The Windows gate requires STA, two bound button events and a matching
software-rendered pixel. The first child in the stack is a left-aligned
32 × 32 XAML swatch. The app checks that its offset is zero, renders it
into a bitmap and samples the center. It inspects the paths and hashes
of loaded modules, including DirectWriteForwarder and wpfgfx. The driver repeats the launch from a
working copy. Removing PresentationFramework.dll from that copy must
trigger the missing-DLL guard.
Inspect `app/receipts.json`, `app/compiler-references.txt`, `app/selection.json`,
`app/loaded.json` and the per-command logs under `WORK`. The fixture does
not exercise WindowsFormsIntegration or PresentationUI.

## Measure WPF edits

Use a disposable source archive and keep the complete producer workspace,
its `rc` SDK, `inputs.json`, declared tools and the ProjectSync build from
the same checkout. Keep `DOTNET_ROOT` set to the 11.0.100 SDK used to run
the producer driver. Run the standalone consumer once with execution
logging enabled and use the same short work path for the edit run.

```sh
"$DESKTOP_DOTNET" "$DESKTOP" wpf-consumer "$PRODUCER" "$WORK" --trace
"$DESKTOP_DOTNET" "$DESKTOP" wpf-edits "$PRODUCER" "$WORK"
```

The edit run requires both successful launches and the missing-DLL
failure. It adds an observation of the button automation peer's class,
then changes the XAML swatch color, the shared click message and the
source peer's class name independently. It restores each file before
continuing. The XAML edit must change both MainWindow BAML and the
consumer assembly. The benchmark checks consumer Sync and launches the
app in every phase. It repeats producer Sync before the edits, during
the framework edit and after recovery.

Inspect `app/receipts.json` and `app/*.execution.json` for the initial run,
then `measurements.json` and the per-phase execution logs for the edited
app. Recovery checks both graphs against a fresh output base on the same
host and local disk cache.

## Combine WPF and WinForms

Prepare the WPF producer above and a disposable
[six-entry WinForms producer](../winforms-direct.md#run-on-windows-x64)
through Init. Set `FORMS` to the latter's root. After Init, remove its
`dotnet.sdk(...)` declaration and keep `use_repo(dotnet, "dotnet")`. Both
graphs must share the identical registered RC1 SDK from `wpf_graph`.
The consumer adds public workspace and archive targets to the disposable
WinForms BUILD file. Use a fresh `WORK` outside both producers. Optionally
pass `--disk-cache` with the earlier WPF consumer's local cache directory.

```sh
"$DESKTOP_DOTNET" "$DESKTOP" wpf-consumer "$PRODUCER" "$WORK" --forms "$FORMS"
```

This mode adds the WinForms targeting and runtime packs to the WPF app.
The WinForms graph supplies Accessibility and overlapping dependencies.
System.Security.Permissions brings in System.Windows.Extensions transitively,
so the project excludes that package's assets. The driver rejects duplicate
or package-based host bindings for all 51 managed products. With
`--build-only` it stops after checking the app, both inventories and Sync.

On Windows the same STA thread opens the form while the XAML window is
open. The app resolves the 22 WinForms assemblies by name and verifies
their paths and hashes. It checks form and button handles, both sets of
click events and a software-rendered swatch. Each of two working copies
must launch before the driver removes just PresentationFramework.dll or just
System.Windows.Forms.dll. Each failure must identify the missing product.
See `app/forms-selection.json` and the `forms` section of `app/loaded.json`.
