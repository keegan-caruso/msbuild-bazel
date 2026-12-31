# Open graph design-time state in Zed

Exports a C# `DesignTimeBuild` report into a fresh, writable snapshot so Zed's C# extension runs **csharp-ls 0.30.0** against static project descriptors without loading authored SDK projects.

## Prerequisites

- Matching SDK **11.0.101** (`RULES_MSBUILD_DOTNET_ROOT`), Bash, Zed + its [C# extension](https://zed.dev/docs/languages/csharp) (tested on macOS ARM64).
- Extracted `csharp-ls` archive matching [client-pin.json](client-pin.json) (`tools/net11.0/any/CSharpLanguageServer.dll`).

## Export and open

Declare `app_graph(name = "editor", target = "DesignTimeBuild")`, build `//:editor`, then run from the rules checkout:

```bash
export RULES_MSBUILD_DOTNET_ROOT=/path/to/matching/sdk
apps=(bash scripts/managed.sh tests/graph_build/Applications/Applications.csproj)
"${apps[@]}" editor-export \
  --report /path/to/editor.graph/report.json \
  --workspace /path/to/editor.graph/workspace \
  --sdk "$RULES_MSBUILD_DOTNET_ROOT" --output /tmp/fresh-editor-snapshot
"${apps[@]}" editor-zed \
  --sdk "$RULES_MSBUILD_DOTNET_ROOT" \
  --server /path/to/csharp-ls/tools/net11.0/any/CSharpLanguageServer.dll \
  --export /tmp/fresh-editor-snapshot
zed --new /tmp/fresh-editor-snapshot
```

## Notes

- The output directory must be new and outside the source workspace; **edits inside the snapshot do not write back to authored sources**.
- Single-configuration C# graphs only. Refresh manually by rebuilding `//:editor` and exporting to a fresh directory.
- For live edits on authored sources, see [local Debug watch](../../docs/advanced.md#editor-snapshots-debug-watch-and-profiling).
