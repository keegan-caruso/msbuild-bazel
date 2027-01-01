# WinForms source packs, consumer, and suites

Build the `DesktopQualification` driver first (see [DesktopQualification/README.md](../DesktopQualification/README.md)). Use fresh Windows x64 directories outside Git.

## Direct WinForms graph, packs, and consumer

In Git Bash, set `RULES` to this checkout, `WINFORMS` to a dotnet/winforms clone, and `PRODUCER`, `INIT_BASE`, and `CONSUMER` to separate new Windows paths. The [solution](../../desktop/Desktop.slnx) includes the design facades and every dependency so MSBuild selects Release for all projects. The SDK repository name `winforms_sdk` keeps this producer distinct from WPF in combined builds.

```sh
export BAZEL_SH='C:/Program Files/Git/usr/bin/bash.exe'
export MSYS2_ARG_CONV_EXCL='*'
export RULES_MSBUILD_BAZELISK="$(cygpath -m "$(command -v bazelisk.exe)")"
cd "$RULES"
export USE_BAZEL_VERSION="$(cat .bazelversion)"
mkdir "$PRODUCER"
git -C "$WINFORMS" -c core.autocrlf=false -c core.eol=lf archive b49a70610a82133a395227d80efce1ed2c296131 | tar -xf - -C "$PRODUCER"
cp tests/desktop/Desktop.slnx "$PRODUCER/"
cat > "$PRODUCER/MODULE.bazel" <<EOF
module(name = "winforms_live")
bazel_dep(name = "rules_msbuild", version = "0.0.0")
local_path_override(module_name = "rules_msbuild", path = "$(cygpath -am "$RULES")")
dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
dotnet.sdk(name = "winforms_sdk", version = "11.0.100-rc.1.26425.128", platforms = ["win-x64"])
use_repo(dotnet, dotnet = "winforms_sdk")
register_toolchains("@dotnet//:all")
EOF
"$RULES_MSBUILD_BAZELISK" build //tests/desktop:win_System.Windows.Forms
cat bazel-bin/tests/desktop/win_System.Windows.Forms.json > "$PRODUCER/mappings.json"
cd "$PRODUCER"
"$RULES_MSBUILD_BAZELISK" --output_base="$INIT_BASE" run --jobs=2 @rules_msbuild//:init -- --solution Desktop.slnx --mappings mappings.json
"$DESKTOP_DOTNET" "$(cygpath -am "$DESKTOP")" winforms-direct "$PRODUCER" "$CONSUMER" --run
```

## Additional subcommands

| Command | Purpose |
| --- | --- |
| `winforms-live-products` / `winforms-source` / `winforms-layouts` | Portable live-product and snapshot compile-only layout checks |
| `winforms-compare` / `winforms-edits` | Output hash comparison and resource/library/upstream edit invalidation |
| `winforms-suites` | Paired upstream `System.Windows.Forms.Primitives` and `Core` test comparison |

Detailed historical runbooks and RC1 Session 0 logs are preserved at [`bf9f3fed`](https://github.com/keegan-caruso/msbuild-bazel/tree/bf9f3fed/tests/graph_build/upstream).
