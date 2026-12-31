# WinForms source packs, consumer, and suites

Build the `DesktopQualification` driver first (see [DesktopQualification/README.md](../DesktopQualification/README.md)). Use fresh Windows x64 directories outside Git.

## Direct WinForms graph, packs, and consumer

```sh
export BAZEL_SH='C:/Program Files/Git/usr/bin/bash.exe'
export MSYS2_ARG_CONV_EXCL='*'
export RULES_MSBUILD_BAZELISK="$(cygpath -m "$(command -v bazelisk.exe)")"
cd "$RULES"
bazelisk build //tests/desktop:win_System.Windows.Forms
cat bazel-bin/tests/desktop/win_System.Windows.Forms.json > "$PRODUCER/mappings.json"
cd "$PRODUCER"
"$RULES_MSBUILD_BAZELISK" --output_base="$INIT_BASE" run --jobs=2 @rules_msbuild//:init -- --solution Desktop.slnx --mappings mappings.json
"$DESKTOP_DOTNET" "$DESKTOP" winforms-direct "$PRODUCER" "$CONSUMER" --run
```

## Additional subcommands

| Command | Purpose |
| --- | --- |
| `winforms-live-products` / `winforms-source` / `winforms-layouts` | Portable live-product and snapshot compile-only layout checks |
| `winforms-compare` / `winforms-edits` | Output hash comparison and resource/library/upstream edit invalidation |
| `winforms-suites` | Paired upstream `System.Windows.Forms.Primitives` and `Core` test comparison |

Detailed historical runbooks and RC1 Session 0 logs are preserved at [`bf9f3fed`](https://github.com/keegan-caruso/msbuild-bazel/tree/bf9f3fed/tests/graph_build/upstream).
