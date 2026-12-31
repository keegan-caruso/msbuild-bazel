# WPF source packs, consumer, and suites

Requires a built 91-project WPF runtime graph (see [desktop11.md](desktop11.md)) and the `DesktopQualification` driver ([DesktopQualification/README.md](../DesktopQualification/README.md)).

## Verify inventory and build packs

```powershell
$graph = Get-Item D:\r\o\execroot\_main\bazel-out\*\bin\graph.graph
& "$env:DOTNET_ROOT/dotnet.exe" run --project tests/graph_build/DesktopQualification -c Release -- `
  wpf-inventory $products D:\r\w --workspace "$graph\workspace"
```

## Consumer, edits, and upstream suites

| Command | Purpose |
| --- | --- |
| `wpf-consumer` | Build and run an SDK-style WPF app (or combined WPF + WinForms app) against source-built packs |
| `wpf-edits` | Independent XAML, shared C#, and upstream framework edit/revert checks |
| `wpf-suites` | Paired upstream `System.Xaml`, `WindowsBase`, and `PresentationCore` test comparison |

Detailed historical inventory CSVs and RC1 Session 0 logs are preserved at [`bf9f3fed`](https://github.com/keegan-caruso/msbuild-bazel/tree/bf9f3fed/tests/graph_build/upstream/wpf).
