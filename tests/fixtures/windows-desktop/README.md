# Windows desktop graph fixture

Run on native Windows x64 from the rules checkout. Set `DOTNET_ROOT` to the SDK 11.0.100 directory.

```powershell
$env:RULES_MSBUILD_BAZEL = 'C:\path\to\bazelisk.exe'
$env:BAZEL_SH = 'C:/path/to/git/usr/bin/bash.exe'
& "$env:DOTNET_ROOT/dotnet.exe" run --project tests/graph_build/DesktopQualification -c Release -- windows-desktop C:\fresh-desktop-results
```

Use the pinned Bazel and Git Bash prerequisites described in
[Windows support](../../../docs/support.md#windows-qualification-in-progress).
The SDK is acquired through `dotnet.sdk`, with `platforms = ["win-x64"]`.
Its Windows archive contains the WindowsDesktop SDK, reference pack and runtime;
no installed desktop workload or host SDK repository is used by the graph.

The driver copies this fixture, runs sync and `--check`, and adds public
`app_graph` and `msbuild_graph_binary` targets. WPF uses the normal `UseWPF`
property, implicit `Page` items and an explicit sync item mapping. Its STA entry
point loads compiled XAML and invokes the bound button event twice. WinForms
uses `UseWindowsForms`, creates a form handle, processes messages and invokes a
button event twice. Both depend on the ordinary `Logic` project.

The graph retains intermediates and requests the intermediates and diagnostics
output groups. The driver reads compiled BAML from graph.graph/intermediates
and the application and library DLLs from graph.graph/workspace.

A second build edits the shared C# source and WPF XAML, checks changed BAML and
library bytes, runs both public binaries again and checks the generated contract.
Logs, execution records, graph reports and output hashes stay in the requested
results directory. The driver shuts down only its own Bazel server.

This fixture checks control creation and event behavior under the caller's
Windows desktop. It does not check visible rendering, interactive input,
designers, publishing, installation or filesystem isolation.
