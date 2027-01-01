# Generate BUILD files with Gazelle

Optional Go module (core rules have no Go dependency) that runs [ProjectSync inspection](../docs/reference.md#inspect-a-workspace-msbuild_inspect) once on a trusted .NET workspace and emits `msbuild_*` targets.

## Setup

Add both modules to `MODULE.bazel`:

```starlark
bazel_dep(name = "rules_msbuild", version = "0.1.0")
bazel_dep(name = "rules_msbuild_gazelle", version = "0.1.0")
local_path_override(module_name = "rules_msbuild", path = "../msbuild-bazel")
local_path_override(module_name = "rules_msbuild_gazelle", path = "../msbuild-bazel/gazelle")

dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
dotnet.sdk(version = "11.0.101")
```

In root `BUILD.bazel`:

```starlark
load("@rules_msbuild_gazelle//:defs.bzl", "msbuild_gazelle")

msbuild_gazelle(name = "gazelle")
```

For Traversal, pass `sdk_packages = ["@nuget//:microsoft.build.traversal__4.1.82"]`. NuGet packages require an existing [NuGet lock](../docs/getting-started.md) (Gazelle does not restore or update locks).

## Usage

```sh
bazelisk run //:gazelle
bazelisk run //:gazelle -- --mode=diff
```

Targets use the lowercased project basename (punctuation → `_`). Keep generated comments so Gazelle tracks ownership; use `# keep` on rules/attributes to preserve manual edits (`tags`/`visibility` survive regeneration). Change configuration in `root` layout by setting `configuration = "Debug"` on `contract` and rerunning.

## One package per project directory

Add `# gazelle:msbuild_layout per_project` to root `BUILD.bazel` and run from the root to emit [per-package targets](../docs/reference.md#separate-bazel-packages) (`//src/Library:library`, `//App:app`, `//Tests:tests`). Supports C#, F# (requires `FSharp.Core` in `package_lock`), VB, and `TargetFrameworks` (`frameworks = [...]`; add `framework = "...", # keep` to select a non-default TFM). Gazelle adds literal `exports_files` for shared inputs. Default `root` layout requires single-TFM C# for groups; whole-graph mode and Publish require `root` layout.

In `per_project` mode Gazelle generates an explicit contract for each subpackage project. A project uses full Sync if it or a transitive dependency requires it. Projects connected by references or a shared root contract use the same package lock when any of them needs packages.

## Root directives

| Directive in root `BUILD.bazel` | Effect |
| --- | --- |
| `# gazelle:exclude vendor` | Exclude a directory or glob before MSBuild evaluation (repeatable) |
| `# gazelle:msbuild_entry src/dirs.proj` | Follow references from this entry (defaults to root `dirs.proj` if present, else all projects) |
| `# gazelle:msbuild_layout per_project` | One BUILD file per project directory (default: `root`) |
| `# gazelle:msbuild_mode whole` | Single-graph build (default: `groups`) |
| `# gazelle:msbuild_publish true` | Add a Publish graph and `<app>_publish` layouts |
| `# gazelle:msbuild_package_lock @deps//:packages` | Override default `@nuget//:packages` lock |

## Test the extension

From `gazelle/`: `bazelisk test //:msbuild_test && bash test.sh` (requires Bash, Bazelisk, `jq`).
