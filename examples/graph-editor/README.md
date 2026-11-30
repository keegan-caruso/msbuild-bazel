# Open graph design-time state in Zed

This example exports a C# `DesignTimeBuild` report into a fresh, writable editor snapshot. Zed's ordinary C# extension runs the unmodified **csharp-ls 0.29.0** server (Roslyn **5.12.0**) against import-free static project descriptors. Sources, compiler arguments, framework references and project edges come from the graph report; the editor does not load the authored SDK projects. Bazel remains the build interface; these descriptors are metadata transport, not build projects.

## Prerequisites

- The provided `server.sh` wrapper was tested on macOS ARM64.
- The server archive pinned in [client-pin.json](client-pin.json): verify its SHA-256 and extract it into a tool directory. Its entry point is `tools/net11.0/any/CSharpLanguageServer.dll`.

## Export and open a snapshot

After normal sync, declare `app_graph(name = "editor", target = "DesignTimeBuild")` (see DesignTimeBuild configuration) and build `//:editor`. Then, from this repository:

The exporter writes `graph.slnx` with the configured build type and one entry per exported project; Zed opens that solution. Existing snapshots containing `graph.sln` can still be configured.

## Snapshot boundaries

- The output directory must be outside the source workspace and must not already exist.
- Only one configured C# node per project and a single configuration are supported; duplicate configured paths are rejected.
- Files are copied independently before being made writable. **Editor changes affect these copies, not authored sources.** Apply wanted edits to authored sources explicitly.
- Refresh manually by rerunning sync and `DesignTimeBuild`, exporting to a new directory, and opening that snapshot. There is no automatic refresh or writeback.
- For live edits on authored sources, use the separate local Debug watch workflow.

See [graph editor snapshot qualification](../../docs/support.md) for measured Zed/SLNX evidence, scope limits, and qualification harness commands.
