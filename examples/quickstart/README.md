# Quick start

Use a pinned downloaded SDK. Requires Bazelisk and OS .NET prerequisites. For Razor, HTTP, published assets, and declared NuGet packages, see [catalog-web](../catalog-web/README.md).

## Downloaded SDK

Copy this example beside a pinned development checkout that provides build-time contracts. Release 0.1.0 predates this feature.

```sh
cp -R msbuild-bazel/examples/quickstart my-app
cd my-app
bazel run //:app
bazel test //:tests
```

Prints `Hello from MSBuild and Bazel` using a Bazel-supplied SDK (no host SDK required). [global.json](global.json) pins 11.0.100 with roll-forward disabled; [MODULE.bazel](MODULE.bazel) selects it:

```starlark
dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
dotnet.sdk(name = "dotnet", global_json = "//:global.json")
use_repo(dotnet, "dotnet")
register_toolchains("@dotnet//:all")
```

On Windows, add `platforms = ["win-x64"]` or `platforms = ["win-arm64"]` to `dotnet.sdk` in the copied example’s `MODULE.bazel`. Run the same two Bazel commands from Git Bash. See [Windows prerequisites and qualification](../../docs/support.md).

The first build writes SDK URLs and hashes to `MODULE.bazel.lock`. Commit the lockfile and [global.json](global.json) together. To change SDKs, edit the pin, rebuild and review the lockfile.

[BUILD.bazel](BUILD.bazel) gives ProjectSync and GraphBuild the same source list. Bazel generates the graph under `bazel-bin` and reruns preparation when you add or change a project or source file. To inspect the contract alone, run `bazel build //:contract`. There are no graph files to commit.

The app and test targets select their assemblies by path. If you change the target framework, output path or assembly name, update those paths in `BUILD.bazel`. Add any new imports, configuration or other inputs to `SOURCES`. The [web example](../catalog-web/BUILD.bazel) also demonstrates Publish and locked NuGet packages.
