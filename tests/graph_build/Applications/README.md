# Application checks

Run from the checkout. The managed driver uses the pinned SDK. Set
`RULES_MSBUILD_BAZELISK` if Bazelisk is outside PATH. Use fresh output directories.

```bash
apps=(bash scripts/managed.sh tests/graph_build/Applications/Applications.csproj)
"${apps[@]}" avalonia /tmp/new-avalonia
"${apps[@]}" blazor-wasm /tmp/new-wasm --browser "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
"${apps[@]}" blazor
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
