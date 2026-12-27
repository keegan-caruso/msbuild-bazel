# Portable WinForms source consumer

Build the [desktop driver](../DesktopQualification/README.md) and set `DESKTOP_DOTNET` and `DESKTOP` before running the shell commands.

Use a fresh pinned WinForms archive and the macOS module/mappings from
[desktop11.md](desktop11.md#managed-probes-on-macos-arm64). Select the three-entry
`Desktop.slnx` shown in [desktop.sh](../../desktop/desktop.sh): Forms, Drawing
facade and VB facade. Set `RULES` to the rules checkout, `BASE` to a fresh
absolute Bazel output base, and `PRODUCTS`/`CONSUMER` to fresh absolute directories.

```sh
export USE_BAZEL_VERSION="$(cat "$RULES/.bazelversion")"
bazelisk --output_base="$BASE" run @rules_msbuild//:init -- --solution Desktop.slnx --mappings mappings.json
bazelisk --output_base="$BASE" build //:workspace --jobs=2
"$DESKTOP_DOTNET" "$DESKTOP" winforms-live-products bazel-bin/graph.graph/workspace nuget.lock.json "$BASE/external" "$PRODUCTS" --consumer "$CONSUMER" --portable-macos
cd "$CONSUMER"
bazelisk --output_base="${BASE}-consumer" run //:sync
printf '%s\n' 'load(":graph.generated.bzl", "app_graph")' 'app_graph(name="graph", profile_build=True)' >> BUILD.bazel
bazelisk --output_base="${BASE}-consumer" build //:graph --jobs=2 --output_groups=+diagnostics
"$DESKTOP_DOTNET" "$DESKTOP" winforms-source verify-references "$PRODUCTS/manifest.json" bazel-bin/graph.graph/workspace/bin/Release/net11.0-windows/source.references.txt
bazelisk --output_base="${BASE}-consumer" run //:sync -- --check
```

The [live recipe](winforms-live-products.json) requires seven actual source
reference outputs; Accessibility and both facades explicitly use implementations.
Unlike the historical bin-only CSV, the source-produced dependency graphs add
Forms.Design, System.CodeDom and the managed EventLog.Messages resource assembly.
The materializer verifies locked package archive hashes and stages 19 assemblies
plus 52 satellites. EventLog.Messages has no generic compile asset and explicitly
uses its runtime DLL as a reference. Package binaries remain package-origin.

This qualifies a portable source build, live byte verification and compiler
selection. It does not qualify Windows execution, STA behavior or desktop packs.
No control code runs in these commands.

For automatic source and package dependencies, use the
[direct layout fixture](winforms-direct.md) immediately after Init.
The [snapshot control](winforms-layouts.md) uses materialized products.
