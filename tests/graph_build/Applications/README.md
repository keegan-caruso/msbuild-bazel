# Application checks

Run from the checkout. The managed driver uses the pinned SDK. Set
`RULES_MSBUILD_BAZELISK` if Bazelisk is outside PATH. Use fresh output directories.
The fast offline controls run under `bazelisk test //tests/suites:application_qualification`.

```bash
apps=(bash scripts/managed.sh tests/graph_build/Applications/Applications.csproj)
"${apps[@]}" avalonia /tmp/new-avalonia
"${apps[@]}" blazor-wasm /tmp/new-wasm --browser "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
"${apps[@]}" blazor
"${apps[@]}" watch /tmp/new-watch
"${apps[@]}" editor /tmp/new-editor
"${apps[@]}" editor /tmp/new-editor --edited
```

- Avalonia needs a graphical macOS ARM64 session with an active display. Each
  build opens a native window and raises two button clicks.
- WebAssembly needs Node 22+ (override with `--node PATH`), Chromium and package
  access. The loopback server uses the fixture's web root, the pinned static
  assets package and the graph's declared intermediate outputs. Chrome must
  run both Razor revisions as Wasm and report two managed clicks per revision.
- Blazor Server uses the [standalone tools](../../../CONTRIBUTING.md#standalone-tools)
  and a verified NuGet package. Set `RULES_MSBUILD_PROJECTSYNC` and
  `RULES_MSBUILD_GRAPHBUILD` to override the Release DLL paths. It checks SSR
  and a real server circuit without running a browser.
- Watch requires macOS ARM64 and Python 3 for the terminal. After qualification,
  run `bash /tmp/new-watch/watch.sh` or `bash /tmp/new-watch/watch-restart.sh`
  and edit `source workspace/Library/Value.cs`. The retained callback builds with
  Bazel and copies mutable DLLs and PDBs. SDK compilation stays disabled.
- The editor commands [export snapshots](../../../examples/graph-editor/README.md)
  with two sets of preprocessor symbols. MSBuild checks each project's literal
  compiler arguments with a failing import in the copied props file.
  Run `editor-zed` on each snapshot with `--rpc-log PATH`, record real
  C# hover and definition traffic and make an unsaved `editedAnswer` edit in
  the edited snapshot. Save RPC logs as `zed-cold-rpc.log` and
  `zed-edited-rpc.log` in the output directory. Verify them with
  `"${apps[@]}" editor-receipt /tmp/new-editor --package FILE --server-root DIR`
  using the pinned csharp-ls archive and extracted server. Overrides
  `--cold-export DIR` and `--edited-export DIR` select relocated snapshots.

For native tool byte parity use `bash scripts/check-native-tools.sh NEW_DIR`
outside Git. To compare an existing bundle, run
`"${apps[@]}" native-aot NEW_DIR TOOLS_DIR RID --archive ARCHIVE`. The tools
directory contains the executables and SHA256SUMS. Omit the option for loose
tools or use `--released` to compare the default registered release. The
verifier checks all bundled executable hashes, including the extra executables
in older releases.
