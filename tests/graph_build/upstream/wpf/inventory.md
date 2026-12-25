# WPF DLL comparison

Use the original `products.csv` from [Windows x64 run 50550024587](https://github.com/keegan-caruso/msbuild-bazel/actions/runs/50550024587) and the [pinned WPF checkout](https://github.com/dotnet/wpf/tree/ae7ab9b222d2af2bfb33cef2ee008252b49b5a2f). The probe checks both the CSV and [ShippingProjects.props](https://github.com/dotnet/wpf/blob/ae7ab9b222d2af2bfb33cef2ee008252b49b5a2f/eng/WpfArcadeSdk/tools/ShippingProjects.props) by SHA-256.

```sh
python3 tests/graph_build/wpf_inventory.py "$PRODUCTS_CSV" "$WPF_SOURCE" > control.json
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

These origins describe the control binlog. The [desktop graph driver](Build.cs) selects IJW 11.0.0-rc.1.26425.128. The x64 DLL in the archived Windows SDK D3D redist ZIP differs from the control DLL by SHA-256.

To compare candidate DLLs, add any of the following options. Use dedicated WPF directories.

- `--workspace "$GRAPH/workspace"` checks runtime owners at their original paths under `artifacts/bin`, including both IJW copies.
- `--runtime "$RUNTIME/runtimes/win-x64"` checks `native` and `lib/net11.0`. With `--workspace`, every runtime DLL must match its source or redist project output.
- `--references "$REF/ref/net11.0"` checks the handcrafted reference inventory.

Missing files, unexpected layout DLLs and known control cycle hashes fail. SHA-256 differences from the historical control are reported separately. Synthetic layouts exercised all three options, including rejection of an extra DLL and a mismatched IJW copy. This checks DLL inventories only. It does not establish producer provenance for arbitrary bytes, verify assembly metadata or qualify Windows execution.
