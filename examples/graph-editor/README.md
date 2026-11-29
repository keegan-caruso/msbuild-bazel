# Open graph design-time state in Zed

This example exports a C# `DesignTimeBuild` report into a fresh, writable editor snapshot. Zed's ordinary C# extension runs the unmodified **csharp-ls 0.29.0** server (Roslyn **5.12.0**) against import-free static project descriptors. Sources, compiler arguments, framework references and project edges come from the graph report. The editor does not load the authored SDK projects. Bazel remains the build interface; these descriptors are metadata transport, not build projects.

After normal sync, declare `app_graph(name = "editor", target = "DesignTimeBuild")` using the generated graph macro and build `//:editor`. Then, from this repository:

The exporter writes `graph.slnx` with the configured build type and one entry per exported project. Zed opens that solution. Existing snapshots containing `graph.sln` can still be configured.

The export must be outside the source workspace and must not exist. It supports one configured C# node per project and a single configuration; duplicate configured paths are rejected. It copies files independently before making them writable. **Editor changes affect these copies, not authored sources.** Apply wanted changes to authored sources explicitly. Refresh by rerunning sync and DesignTimeBuild, exporting to another fresh directory, and opening that snapshot. This example has no automatic refresh or writeback. The separate [watch workflow](../../docs/support.md#qualified-sdks) operates on authored sources.

## Qualification

On native macOS ARM64 / Bazel **9.3.3** / SDK **11.0.100**, Zed **1.28.1** with C# extension **1.3.0** and the pinned server loaded three graph-linked projects. Normal hover returned `int answer`; Go to Definition navigated across the project edge to the active declaration. Changing only a graph preprocessor symbol, resyncing and exporting a fresh snapshot changed hover to `string answer` and selected the other declaration, with identical authored C# bytes. An unsaved editor rename produced `string editedAnswer`; the copied disk file remained unchanged. No graph project DLL was compiled.

The original Zed session used the classic solution format. On SDK 11.0.100, MSBuild validated the new `graph.slnx` with all three projects selected for `Release|AnyCPU`, and csharp-ls loaded both the cold and edited SLNX snapshots. A separate real-server load passed for both snapshots with a copied `Directory.Build.props` importing a nonexistent file, proving the static descriptors avoid authored project evaluation. That canary check is separate from the observed GUI session. Qualification covers these semantic operations, not arbitrary editor features, analyzers, designers, refactoring or other client/server versions.

For the same three-project producer, first build ProjectSync and GraphBuild in Release and set the repository's explicit SDK/Bazel tool overrides. Prepare cold and edited snapshots with:
