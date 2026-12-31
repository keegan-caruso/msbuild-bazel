# Getting started

This guide walks through setting up `rules_msbuild` in a new or existing `.csproj` workspace.

## Prerequisites

- [Bazelisk](https://github.com/bazelbuild/bazelisk) (reads `.bazelversion`; baseline is Bazel **9.4.0**)
- OS prerequisites for the [.NET 11 SDK](https://learn.microsoft.com/dotnet/core/install/)

## 1. Add `rules_msbuild` and a .NET SDK to `MODULE.bazel`

Pin a reviewed commit (or release `0.1.0` with Bazel 9.3.3) and register a downloaded SDK:

```starlark
bazel_dep(name = "rules_msbuild", version = "0.0.0")
git_override(
    module_name = "rules_msbuild",
    remote = "https://github.com/keegan-caruso/msbuild-bazel.git",
    commit = "REPLACE_WITH_REVIEWED_COMMIT",
)

dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
dotnet.sdk(name = "dotnet", version = "11.0.101")  # or global_json = "//:global.json"
use_repo(dotnet, "dotnet")
register_toolchains("@dotnet//:all")
```

Commit `MODULE.bazel` and `MODULE.bazel.lock` together, and pass `--lockfile_mode=error` in CI. Check your local environment anytime with:

```sh
bazel run @dotnet//:doctor -- --storage
```

## 2. Choose a workflow

### Option A: Initialize an existing repository (`msbuild_workspace`)

Start without a root BUILD file when pinning an SDK version directly. For `global_json = "//:global.json"`, Bazel needs a root package before Init can run. Create `BUILD.bazel` containing only `exports_files(["global.json"])`. Init preserves that export in the generated file and refuses to replace other BUILD content.

Run Init from the workspace root.

```sh
bazel run @rules_msbuild//:init
# Or select multiple projects / a solution:
bazel run @rules_msbuild//:init -- --workspace
bazel run @rules_msbuild//:init -- --solution Example.slnx
```

`init` discovers local C#, F#, and VB projects, resolves NuGet packages online (when `PackageReference` is used with a root `NuGet.Config`), writes native lockfiles + `nuget.lock.json`, and generates `BUILD.bazel`, `graph.generated.json`, and `graph.generated.bzl` using `msbuild_workspace`.

For a single app, Init names the aggregate build `workspace` and maps `app` to the selected project. With `--workspace`, `--solution`, or `--traversal`, check the [workspace dictionaries](reference.md#workspace-shortcut-msbuild_workspace) in `BUILD.bazel` for the generated names.

```sh
bazel build //:workspace
bazel run //:app
bazel build //:app_publish
bazel test //:tests
bazel run //:sync -- --check
```

Keep generated locks and graphs fresh with:

```sh
bazel run //:update                    # refresh NuGet locks + sync in a disposable copy
bazel run //:upgrade -- --sdk 11.0.101 # upgrade an exact global.json SDK pin
bazel run //:explain                   # compare changed inputs across incremental builds
```

#### Initialize a Traversal workspace

If your repository uses `Microsoft.Build.Traversal`, pin its SDK in the root `global.json` and add a root `NuGet.Config` with a source for that package.

```json
{
  "sdk": { "version": "11.0.101" },
  "msbuild-sdks": { "Microsoft.Build.Traversal": "4.1.82" }
}
```

For example, a root `dirs.proj` can select two projects and their dependencies.

```xml
<Project Sdk="Microsoft.Build.Traversal">
  <ItemGroup>
    <ProjectReference Include="App/App.csproj" />
    <ProjectReference Include="Tests/Tests.csproj" />
  </ItemGroup>
</Project>
```

```sh
bazel run @rules_msbuild//:init -- --traversal dirs.proj
bazel build //:workspace
bazel test //:tests
```

Init locks the Traversal SDK even when no leaf project has a `PackageReference`. Commit the root and child `packages.lock.json` files with `nuget.lock.json`, the module and the generated declarations. After changing the selected projects, run `bazel run //:update` to refresh the locks, graph and [workspace targets](reference.md#workspace-shortcut-msbuild_workspace).

### Option B: Build-time contracts (no checked-in generated files)

To build without checking in `graph.generated.*` files, declare the entry project and all its inputs once in `BUILD.bazel`. This example builds the app and its library from [quickstart](../examples/quickstart/README.md).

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

Run `bazel run //:app`, replace `Console.WriteLine(Message.Text());` in `App/Program.cs` with `Console.WriteLine("Updated");`, then run again. For this package-free C# contract, Bazel reuses the Sync result and rebuilds the graph with the new source contents. Adding a file to `srcs` or editing a project file reruns Sync. This graph restores inside Build. See [Restore caching](concepts.md#restore-caching-cache_restore) for eligible graphs.

For locked NuGet packages (see [examples/catalog-web](../examples/catalog-web/README.md)), declare `msbuild_nuget_update(name = "update_packages", projects = [...])`, run `bazel run //:update_packages`, add `nuget.lock(name = "nuget", lockfile = "//:nuget.lock.json")` to `MODULE.bazel`, and pass `package_lock = "@nuget//:packages"` to `msbuild_contract`. The graph inherits the source snapshot and lock. Declare `bindings`, `input_paths`, and additional package inventories explicitly.

## Next steps

- Read [Concepts](concepts.md) to understand incremental groups, partitions, and Restore caching.
- Browse the [API reference](reference.md) for all rules, attributes, and build flags.
- See [Advanced workflows](advanced.md) for source-built SDKs, standalone runtimes, custom mappings, and remote execution.
