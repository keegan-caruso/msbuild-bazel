# Runtime preparation and measurement

For the source-built .NET 10 runtime app, see [examples/source-runtime-app](../../examples/source-runtime-app/README.md).

## Recovery demo (Apple silicon)

Requires Apple Container and ≥60 GiB free disk (`--body-edit`, `--resume`, `--archive-producer` supported):

```bash
container system start
bash scripts/setup-runtime-demo.sh "$HOME/runtime-demo"
bash "$HOME/runtime-demo/run.sh" /tmp/runtime-demo-1
bash "$HOME/runtime-demo/run.sh" /tmp/runtime-demo-2 --test-cache=no
```

## Individual stages (Debian 13 ARM64 worker)

```bash
prep=(bash scripts/managed.sh tests/runtime/Preparation/Preparation.csproj)
measure=(bash scripts/managed.sh tests/runtime/Measurement/Measurement.csproj)
"${prep[@]}" self-test && "${measure[@]}" self-test
```

`Preparation` subcommands: `contract`, `downloaded`, `native-inputs`, `native`, `application`, `demo`. `Measurement` subcommands: `recovered`, `raw`, `compare`, `verify`. See [tests/graph_build/upstream/README.md](../graph_build/upstream/README.md) for upstream graph qualification.
