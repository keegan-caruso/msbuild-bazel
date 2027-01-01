# Upstream graph qualification

Run from the repository root on the Debian 13 ARM64 worker with fresh output directories outside the workspace.

```sh
project=tests/graph_build/upstream/Qualification/Qualification.csproj
bash scripts/managed.sh "$project" qualify "$WORKSPACE" "$RESULTS/qualify" --output-base "$BASE"
bash scripts/managed.sh "$project" full-source "$SOURCE_ARCHIVE" "$WORKSPACE" "$RESULTS/raw"
bash scripts/managed.sh "$project" benchmark "$WORKSPACE" "$RESULTS/paired" --output-base "$FRESH_BASE" --samples 3
```

Additional subcommands: `prepare` (stage offline graph from pinned source/NuGet archives), `complete-remote` (producer/consumer HTTP cache recovery and edits), `product-recovery` / `source-trials` (Pipelines body edits against read-only cache), and `suite` (reviewed VSTest suites on a source host).

For experimental .NET 11 Windows desktop source builds, see [desktop11.md](desktop11.md).
