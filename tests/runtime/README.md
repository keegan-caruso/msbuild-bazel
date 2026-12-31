# Runtime preparation and measurement

Use `bash scripts/setup-source-runtime.sh OUTPUT` to build and run [examples/source-runtime-app](../../examples/source-runtime-app/README.md).

## Recovery demo on Apple silicon

Requires Apple Container and ≥60 GiB free disk space:

```bash
container system start
bash scripts/setup-runtime-demo.sh "$HOME/runtime-demo"
bash "$HOME/runtime-demo/run.sh" /tmp/runtime-demo-1
bash "$HOME/runtime-demo/run.sh" /tmp/runtime-demo-2 --test-cache=no
```

Add `--body-edit` to measure a Pipelines edit, `--resume` to resume setup, or `--archive-producer` to remove the stopped producer.

## Individual stages (Debian 13 ARM64 worker)

```bash
prep=(bash scripts/managed.sh tests/runtime/Preparation/Preparation.csproj)
measure=(bash scripts/managed.sh tests/runtime/Measurement/Measurement.csproj)
"${prep[@]}" self-test
"${measure[@]}" self-test
"${prep[@]}" contract "$OUTPUT/mappings.json" --platform linux-arm64 --prepared-restore --resolve-references
```

| Driver command | Purpose |
| --- | --- |
| `downloaded SOURCE OUTPUT --slice=runtime-product --architecture=arm64 --distdir=DIR` | Prepare pinned runtime graph from verified source archive |
| `native-inputs SOURCE OUTPUT arm64` | Verify source archive and bootstrap SDK, write `inputs.json` |
| `native SOURCE OUTPUT --ninja --jobs=4 [--product]` | Prepare CoreCLR (`native component ...` for `libraries`/`host`) |
| `application WORKSPACE NATIVE` | Add app and native declarations to a fresh workspace |
| `demo pack --workspace WORKSPACE --archive FILE` | Export source-only checkpoint |
| `recovered` / `raw` / `compare` / `verify` (`Measurement`) | Compare recovered Bazel CI workload against raw MSBuild |

See [tests/graph_build/upstream/README.md](../graph_build/upstream/README.md) for upstream graph qualification commands.
