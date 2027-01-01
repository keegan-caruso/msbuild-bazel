# Open graph design-time state in Zed

Exports a single-configuration C# `DesignTimeBuild` report into a fresh snapshot for Zed's C# extension (**csharp-ls 0.30.0** matching [client-pin.json](client-pin.json)) with SDK **11.0.101** (`RULES_MSBUILD_DOTNET_ROOT`, tested on macOS ARM64).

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

Output must be a new directory outside the workspace (**edits do not write back**). For live edits, see [local Debug watch](../../docs/advanced.md#editor-snapshots-debug-watch-profiling-and-rbe).
