# Direct WinForms source layouts

Start with the pinned [WinForms archive, module and mapping](desktop11.md#managed-probes-on-macos-arm64)
and the three-project [Desktop.slnx](../../desktop/desktop.sh). Name the producer
module `winforms_live`, keep its RC1 SDK and register that toolchain. Set
`RULES` to this checkout and `PRODUCER` to the extracted source. Use fresh
absolute paths for `CONSUMER`, `INIT_BASE` and `BASE`. Run from macOS ARM64.

```sh
BAZEL="$RULES/scripts/bazel-launcher.sh"
cd "$PRODUCER"
"$BAZEL" --output_base="$INIT_BASE" run @rules_msbuild//:init -- --solution Desktop.slnx --mappings mappings.json
python3 "$RULES/tests/graph_build/winforms_direct.py" "$PRODUCER" "$CONSUMER"
cd "$CONSUMER"
"$BAZEL" --output_base="$BASE" run --jobs=2 //:sync
printf '%s\n' 'load(":graph.generated.bzl", "app_graph")' 'app_graph(name="graph", profile_build=True)' >> BUILD.bazel
"$BAZEL" --output_base="$BASE" build --jobs=2 //:graph
"$BAZEL" --output_base="$BASE" run --jobs=2 //:sync -- --check
"$BAZEL" --output_base="$BASE" aquery 'mnemonic("WinFormsSelect|WinFormsLayoutVerify|MSBuildLayout|MSBuildGraph", deps(//:graph))'
python3 "$RULES/tests/graph_build/winforms_layouts.py" verify bazel-bin/expected-layouts.json bazel-bin/forms_references.layout bazel-bin/forms_runtime.layout
python3 "$RULES/tests/graph_build/winforms_source.py" verify-references bazel-bin/manifest.json bazel-bin/graph.graph/workspace/bin/Release/net11.0-windows/source.references.txt --asset-prefix assets
```

The setup adds exports to the generated producer BUILD file. The consumer
imports that local module and uses its SDK for both graphs. `WinFormsSelect`
reads the graph workspace, lock, [recipe](winforms-live-products.json) and
eight declared package archives. It verifies the archive hashes and exact
satellite inventory, then emits individual members and manifests. Check
that both layout actions consume verified members and the consumer graph
uses both resulting trees. The [snapshot fixture](winforms-layouts.md) is a
separate control.

These app-local layouts retain the [recipe's implementation references](winforms-live.md).
They do not establish complete WindowsDesktop pack coverage or Windows execution.
