# Getting started

Requires [Bazelisk](https://github.com/bazelbuild/bazelisk) (Bazel **9.4.0**) and OS prerequisites for the [.NET 11 SDK](https://learn.microsoft.com/dotnet/core/install/).

## 1. Configure `MODULE.bazel`

Register `rules_msbuild` and a .NET SDK as shown in the [README quick start](../README.md#quick-start) (use `global_json = "//:global.json"` instead of `version` to pin via `global.json`). Commit `MODULE.bazel` and `MODULE.bazel.lock` together and pass `--lockfile_mode=error` in CI.

For an optional environment check, add `use_repo(dotnet, "dotnet")` and run:

```sh
bazel run @dotnet//:doctor -- --storage
```

## 2. Choose a workflow

### Option A: Initialize a workspace (`msbuild_workspace`)

Start without a root `BUILD.bazel` when pinning `version` directly. With `global_json = "//:global.json"`, create a root `BUILD.bazel` containing only `exports_files(["global.json"])`.

```sh
bazel run @rules_msbuild//:init
# Or select multiple projects, a solution, or a Traversal dirs.proj:
bazel run @rules_msbuild//:init -- --workspace
bazel run @rules_msbuild//:init -- --solution Example.slnx
bazel run @rules_msbuild//:init -- --traversal dirs.proj
```

`init` discovers local C#/F#/VB projects, locks NuGet packages online (when `PackageReference` is used with a root `NuGet.Config`), and writes `BUILD.bazel`, `graph.generated.json`, and `graph.generated.bzl`. For Traversal, pin `Microsoft.Build.Traversal` in `global.json` (`msbuild-sdks`) with a root `NuGet.Config`; `init` locks it automatically.

```sh
bazel build //:workspace
bazel run //:app
bazel build //:app_publish
bazel test //:tests
bazel run //:sync -- --check
```

With `--workspace`, `--solution`, or `--traversal`, check the generated dictionaries in `BUILD.bazel` for target names (see [msbuild_workspace](reference.md#workspace-shortcut-msbuild_workspace)). Keep locks and graphs fresh:

```sh
bazel run //:update                    # refresh NuGet locks + sync in a disposable copy
bazel run //:upgrade -- --sdk 11.0.101 # upgrade an exact global.json SDK pin
bazel run //:explain                   # compare changed inputs across incremental builds
```

### Option B: Build-time contracts (no checked-in generated files)

Declare the entry project and inputs in `BUILD.bazel` (example for [quickstart](../examples/quickstart/README.md)):

```starlark
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_contract", "msbuild_graph", "msbuild_graph_binary")

exports_files(["global.json"])

msbuild_contract(
    name = "contract",
    projects = ["App/App.csproj"],
    srcs = [
        "global.json",
        "App/App.csproj",
        "App/Program.cs",
        "Library/Library.csproj",
        "Library/Message.cs",
    ],
)

msbuild_graph(name = "graph", contract = ":contract")

msbuild_graph_binary(name = "app", graph = ":graph", project = "App/App.csproj")
```

For package-free C# contracts, editing a method body reuses the Sync result and only reruns `//:graph`; adding files or editing `.csproj` files reruns Sync. See [Restore caching](concepts.md#restore-caching-cache_restore) for eligible graphs.

For locked NuGet packages (see [examples/catalog-web](../examples/catalog-web/README.md)), declare `msbuild_nuget_update(name = "update_packages", projects = [...])`, run `bazel run //:update_packages`, add `nuget.lock(name = "nuget", lockfile = "//:nuget.lock.json")` in `MODULE.bazel`, and pass `package_lock = "@nuget//:packages"` to `msbuild_contract`.

## Next steps

- [Concepts](concepts.md) — ownership, incremental groups/partitions, Restore caching
- [API reference](reference.md) — extensions, rules, providers, build flags
- [Advanced workflows](advanced.md) — source-built SDKs/runtimes, `mappings.json`, remote execution
