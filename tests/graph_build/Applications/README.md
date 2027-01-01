# Application checks

Offline controls run under `bazelisk test //tests/suites:application_qualification`. Run live probes from the checkout with fresh output directories (set `RULES_MSBUILD_BAZELISK` if Bazelisk is outside `PATH`):

```bash
apps=(bash scripts/managed.sh tests/graph_build/Applications/Applications.csproj)
"${apps[@]}" avalonia /tmp/new-avalonia
"${apps[@]}" blazor-wasm /tmp/new-wasm --browser "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
"${apps[@]}" blazor
"${apps[@]}" watch /tmp/new-watch
"${apps[@]}" editor /tmp/new-editor
"${apps[@]}" editor /tmp/new-editor --edited
```

- **Avalonia:** requires macOS ARM64 with an active graphical display.
- **Blazor Wasm:** requires Node 22+ (`--node PATH`), Chromium, and package access.
- **Blazor Server:** uses standalone tools (`RULES_MSBUILD_PROJECTSYNC`, `RULES_MSBUILD_GRAPHBUILD`).
- **Watch:** macOS ARM64 + Python 3; run `watch.sh` or `watch-restart.sh` in the output dir and edit `Library/Value.cs`.
- **Editor:** exports [Zed/csharp-ls snapshots](../../../examples/graph-editor/README.md); verify RPC logs with `editor-receipt`.
- **Artifact tools** — run `"${apps[@]}" artifact-tools NEW_DIR` to check a clean quickstart build, managed action commands, layout, Sync, tests and launchers.
