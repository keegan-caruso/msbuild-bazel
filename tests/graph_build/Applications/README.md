# Application checks

Offline controls run via `bazelisk test //tests/suites:application_qualification`. Run live probes from the checkout with fresh output directories (set `RULES_MSBUILD_BAZELISK` if outside `PATH`):

```bash
apps=(bash scripts/managed.sh tests/graph_build/Applications/Applications.csproj)
"${apps[@]}" avalonia /tmp/new-avalonia           # macOS ARM64 with active display
"${apps[@]}" blazor-wasm /tmp/new-wasm --browser "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"  # Node 22+, Chromium
"${apps[@]}" blazor                               # uses RULES_MSBUILD_PROJECTSYNC / RULES_MSBUILD_GRAPHBUILD
"${apps[@]}" watch /tmp/new-watch                 # macOS ARM64 + Python 3
"${apps[@]}" editor /tmp/new-editor [--edited]    # Zed/csharp-ls snapshot (see examples/graph-editor/README.md)
"${apps[@]}" artifact-tools /tmp/new-at           # clean quickstart build, layout, Sync, tests, launchers
```
