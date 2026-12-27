# Checked WinForms assembly layouts

Build the [desktop driver](../DesktopQualification/README.md) and set `DESKTOP_DOTNET` and `DESKTOP` before running the shell commands.

This compile-only fixture snapshots the verified [live products](winforms-live.md)
into declared file inputs. That upstream source/package handoff is manual; it
is not a Bazel dependency on the upstream source build.

The fixture uses the existing `msbuild_layout` API to produce
`//:forms_references` and `//:forms_runtime`. A checksum action must succeed
before either tree is composed. Each tree includes a deterministic
`.verified.json` marker. The live selection gives 20 reference files and 73
runtime files: 19 references, 19 runtime DLLs, 52 satellites, runtime metadata
and the two markers. The live recipe's implementation-reference fallbacks and
package origins remain unchanged.

```sh
"$DESKTOP_DOTNET" "$DESKTOP" winforms-layouts prepare "$PRODUCTS/manifest.json" "$PRODUCTS" "$CONSUMER" --portable-macos
cd "$CONSUMER"
"$BAZEL" --output_base="$BASE" run //:sync
printf '%s\n' 'load(":graph.generated.bzl", "app_graph")' 'app_graph(name="graph", profile_build=True)' >> BUILD.bazel
"$BAZEL" --output_base="$BASE" build //:graph --jobs=2 --output_groups=+diagnostics
"$DESKTOP_DOTNET" "$DESKTOP" winforms-layouts verify expected-layouts.json bazel-bin/forms_references.layout bazel-bin/forms_runtime.layout
"$DESKTOP_DOTNET" "$DESKTOP" winforms-source verify-references "$PRODUCTS/manifest.json" bazel-bin/graph.graph/workspace/bin/Release/net11.0-windows/source.references.txt
"$BAZEL" --output_base="$BASE" run //:sync -- --check
```

Set the variables as in the live-products instructions, using fresh absolute
`CONSUMER` and `BASE` paths. Sync and the consumer graph directly depend on both
tree targets through `inputs`. Default None globs are disabled, so the graph
has no direct `producer/` inputs. There is no authored `assets` directory:
`HintPath` and the final compiler selection both read the declared `assets/ref`
binding; runtime copy items read `assets/runtime`.

On macOS ARM64 the live compile passed exact tree/member checks, compiler
path/digest checks and Sync `--check`. A corrupt reference failed the checksum
action; a missing runtime DLL blocked the graph as a missing input; restoration
passed. These are app-local assembly trees, not complete WindowsDesktop packs.
Windows execution, STA events and runtime-host composition remain unqualified.
