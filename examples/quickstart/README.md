# Quick start

Two SDK options for one app graph (app, library, executable test; no NuGet packages): download a pinned SDK, or consume a complete Bazel source-built SDK. Requires Bazelisk and OS .NET prerequisites. For Razor, HTTP, published assets, and declared NuGet packages, see [catalog-web](../catalog-web/README.md).

## Downloaded SDK

Use the [versioned release](../../docs/api.md#pin-update-and-roll-back-the-rules) or copy this example beside a pinned rules checkout. The commands below use the checkout layout.

```sh
cp -R msbuild-bazel/examples/quickstart my-app
cd my-app
bazel run //:app
bazel test //:tests
bazel run //:sync -- --check
```

Prints `Hello from MSBuild and Bazel` using a Bazel-supplied SDK (no host SDK required). [global.json](global.json) pins 11.0.100 with roll-forward disabled; [MODULE.bazel](MODULE.bazel) selects it:

```starlark
dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
dotnet.sdk(name = "dotnet", global_json = "//:global.json")
use_repo(dotnet, "dotnet")
register_toolchains("@dotnet//:all")
```

On Windows, add `platforms = ["win-x64"]` or `platforms = ["win-arm64"]` to `dotnet.sdk` in the copied example’s `MODULE.bazel`. Run the same three commands from Git Bash. See [Windows prerequisites and qualification](../../docs/support.md#windows-qualification-in-progress).

First build resolves release metadata and writes SDK URLs/hashes to `MODULE.bazel.lock` (commit it); later builds reuse and hash-verify those archives. To change SDK versions: edit `global.json`, rerun sync, and commit the updated lockfile and graph. Adapters follow the selected SDK's bundled framework/MSBuild (no SDK-version registration needed). Build servers can enforce locks with `--lockfile_mode=error`. See [SDK configuration](../../docs/api.md#sdks). With a roll-forward policy, `bazel run @dotnet//:update -- --sync //:sync` refreshes SDK selection and graph (review/commit diff). Optional [declared runtimes](../../docs/api.md#runtimes) select the app/test host independently.

Web/Razor apps use the same SDK declaration (bundled ASP.NET provides the default host). To run framework-dependent published outputs:

```starlark
app_graph(name = "published", target = "Publish")
msbuild_graph_binary(name = "published_app", graph = ":published", project = "App/App.csproj")
```

Run `bazel run //:published_app`; the macro supplies the publish directory and declared assets (resync after project/input changes).

[BUILD.bazel](BUILD.bazel) declares sync and uses the committed generated macro:

```starlark
load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_binary", "msbuild_graph_test")
load(":graph.generated.bzl", "app_graph")

msbuild_sync(name = "sync", projects = ["App/App.csproj", "Tests/Tests.csproj"])
app_graph(name = "graph")
msbuild_graph_binary(name = "app", graph = ":graph", project = "App/App.csproj")
msbuild_graph_test(name = "tests", graph = ":graph", project = "Tests/Tests.csproj")
```

For a shorter BUILD file in a development checkout, use the [application shortcut](../../docs/api.md#application-shortcut) shown in the [source SDK example](../source-sdk-app/BUILD.bazel). It works with either compiler. It adds `bazel build //:publish` for the app layout. Run `bazel run //:sync` after project, import, package or explicit source-list changes and commit both generated files. Method-body edits build immediately.

## Source-built SDK

On Ubuntu 26.04 ARM64 use the [standalone source SDK example](../source-sdk-app/README.md) in a checkout containing this feature. It registers the source producer and runs the same app, library and tests. For an existing workspace, replace the downloaded SDK declaration with [dotnet.source_sdk](../../docs/api.md#sdks). The app targets and project files stay the same.

For a separately built execution runtime see [source runtime app](../source-runtime-app/README.md). For a custom SDK producer, use the [toolchain handoff](../../docs/api.md#sdks).
