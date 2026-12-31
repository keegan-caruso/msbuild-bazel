# Open graph design-time state in Zed

This example exports a C# `DesignTimeBuild` report into a fresh, writable editor snapshot. Zed's ordinary C# extension runs the unmodified **csharp-ls 0.30.0** server against import-free static project descriptors. Sources, compiler arguments, framework references and project edges come from the graph report; the editor does not load the authored SDK projects. Bazel remains the build interface; these descriptors are metadata transport, not build projects.

## Prerequisites

- Matching retained SDK **11.0.101**, Bash, Zed and its [C# extension](https://zed.dev/docs/languages/csharp). Set `RULES_MSBUILD_DOTNET_ROOT` to the SDK root containing `dotnet`.
- The provided `server.sh` wrapper was tested on macOS ARM64.
- The server archive pinned in [client-pin.json](client-pin.json): verify its SHA-256 and extract it into a tool directory. Its entry point is `tools/net11.0/any/CSharpLanguageServer.dll`.

## Export and open a snapshot

After normal sync, declare `app_graph(name = "editor", target = "DesignTimeBuild")` (see [DesignTimeBuild configuration](../../docs/api.md#build-and-artifacts)) and build `//:editor`. Then, from this repository:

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

The exporter writes `graph.slnx` with the configured build type and one entry per project. The Zed command also supports existing `graph.sln` snapshots and refuses to overwrite `.zed/settings.json`. Keep the checkout and SDK available for the [server wrapper](server.sh).

## Snapshot boundaries

- The output directory must be outside the source workspace and must not already exist.
- Only one configured C# node per project and a single configuration are supported; duplicate configured paths are rejected.
- Files are copied independently before being made writable. **Editor changes affect these copies, not authored sources.** Apply wanted edits to authored sources explicitly.
- Refresh manually by rerunning sync and `DesignTimeBuild`, exporting to a new directory, and opening that snapshot. There is no automatic refresh or writeback.
- For live edits on authored sources, use the separate [local Debug watch workflow](../../docs/api.md#local-debug-source-paths-and-watch).

See [graph editor snapshot qualification](../../docs/support.md#graph-editor-snapshots) for measured Zed/SLNX evidence, scope limits, and qualification harness commands.
