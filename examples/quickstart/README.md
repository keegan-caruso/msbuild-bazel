# Quick start

Use a pinned downloaded SDK. Requires Bazelisk and OS .NET prerequisites.
The example contains an app, library and executable test; no NuGet packages.
For Razor, HTTP, published assets and declared NuGet packages, see the
[five-project catalog app](../catalog-web/README.md).

## Downloaded SDK

Copy beside a pinned rules checkout; adjust `local_path_override` if needed:

```sh
cp -R msbuild-bazel/examples/quickstart my-app
cd my-app
bazel run //:app
bazel test //:tests
bazel run //:sync -- --check
```

The app prints `Hello from MSBuild and Bazel`. Bazel supplies the SDK; a host SDK
installation is unnecessary. [global.json](global.json) pins 10.0.400 with roll-forward
disabled. [MODULE.bazel](MODULE.bazel) selects it:

```starlark
dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
dotnet.sdk(name = "dotnet", global_json = "//:global.json")
use_repo(dotnet, "dotnet")
register_toolchains("@dotnet//:all")
```

The first build resolves release metadata and writes SDK URLs/hashes to
`MODULE.bazel.lock`; commit it. Later builds reuse that selection and verify the
archive hashes. To change SDK versions, edit `global.json`, rerun project sync,
and commit the updated lockfile and graph. The adapters follow the selected SDK's
bundled framework/MSBuild; no SDK-version registration is needed. Build servers can use
`--lockfile_mode=error` to reject stale locks.
For a roll-forward policy, `bazel run @dotnet//:update -- --sync //:sync` deliberately
refreshes the SDK selection and generated graph; review and commit their diff.
An optional declared runtime selects the app/test host
independently of the compilation SDK.

Web/Razor apps use the same SDK declaration; its bundled ASP.NET framework supplies
the default execution host. To run framework-dependent published outputs:

```starlark
app_graph(name = "published", target = "Publish")
msbuild_graph_binary(name = "published_app", graph = ":published", project = "App/App.csproj")
```

Run `bazel run //:published_app`. The generated macro supplies the publish directory
and declared assets; sync after changing the project or adding inputs.

[BUILD.bazel](BUILD.bazel) declares sync, then uses the committed generated macro:

```starlark
load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_binary", "msbuild_graph_test")
load(":graph.generated.bzl", "app_graph")

msbuild_sync(name = "sync", projects = ["App/App.csproj", "Tests/Tests.csproj"])
app_graph(name = "graph")
msbuild_graph_binary(name = "app", graph = ":graph", project = "App/App.csproj")
msbuild_graph_test(name = "tests", graph = ":graph", project = "Tests/Tests.csproj")
```

For a new app, start with only `msbuild_sync`, run it, then add the generated load
and build/run/test declarations. Commit both generated files. Change library method
bodies and build normally; rerun sync after project/import, source-list, package or
configuration changes. `--check` verifies declarations on build servers.

## Incremental reuse

The basic example demonstrates action caching. Cache setup
shows both levels. Closed package inventories or complete sync `srcs` automatically capture
complete SDK compiler/copy selections during a private sync Build; custom task reads
still need contracts. API covers packages, tools and tests;
[support](../../docs/support.md) lists validated scope and limits.
