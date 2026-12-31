# Upstream graph qualification

Run from the repository root on the Debian 13 ARM64 worker with fresh output directories outside the workspace.

## Graph qualification

```sh
project=tests/graph_build/upstream/Qualification/Qualification.csproj
bash scripts/managed.sh "$project" qualify "$WORKSPACE" "$RESULTS/qualify" --output-base "$BASE"
bash scripts/managed.sh "$project" full-source "$SOURCE_ARCHIVE" "$WORKSPACE" "$RESULTS/raw"
bash scripts/managed.sh "$project" benchmark "$WORKSPACE" "$RESULTS/paired" --output-base "$FRESH_BASE" --samples 3
```

Key subcommands:
- `prepare SOURCE_ARCHIVE PACKAGE_FEED OUTPUT [--entry ... | --slice ...]` — stage an offline graph from pinned source and NuGet archives.
- `complete-remote --phase producer|consumer --cache-url URL [--seed-evidence FILE] [--edits]` — producer/consumer HTTP cache recovery and edit controls.
- `product-recovery close PRODUCT_WORKSPACE TRIAL_WORKSPACE` + `source-trials ...` — qualify Pipelines body edits against a read-only cache.
- `suite WORKSPACE VSTEST --slice ...` — declare reviewed VSTest suites on a combined source host.

## Desktop and historical harnesses

- .NET 11 Windows desktop builds: [desktop11.md](desktop11.md), [winforms.md](winforms.md), [wpf.md](wpf.md).
- Historical project-cache, standalone scorecard, and JIT qualification experiments are preserved at [`a7c86358`](https://github.com/keegan-caruso/msbuild-bazel/tree/a7c86358984de8c60915fca651fb8a525895a0f3), [`d72b3ecf`](https://github.com/keegan-caruso/msbuild-bazel/tree/d72b3ecfd7e335b522e6abbb92aa91fe7cc92cd6/tests/graph_build/upstream), and [`3ddc13ed`](https://github.com/keegan-caruso/msbuild-bazel/tree/3ddc13ed/tests/graph_build/upstream).
