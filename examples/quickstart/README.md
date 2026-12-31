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

Prints `Hello from MSBuild and Bazel` using a Bazel-supplied SDK (no host SDK required). [global.json](global.json) pins 11.0.101 with roll-forward disabled; [MODULE.bazel](MODULE.bazel) selects it:

```starlark
dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
dotnet.sdk(
    name = "dotnet",
    global_json = "//:global.json",
    platforms = ["linux-arm64", "linux-x64", "osx-arm64", "osx-x64", "win-x64"],
)
use_repo(dotnet, "dotnet")
register_toolchains("@dotnet//:all")
```

On Windows x64, run the same commands from Git Bash. On Windows ARM64, add `"win-arm64"` to the existing `platforms` list in `MODULE.bazel` first. See [Windows prerequisites and qualification](../../docs/support.md).

The first build writes SDK URLs and hashes to `MODULE.bazel.lock`. Commit the lockfile and [global.json](global.json) together. To change SDKs, edit the pin, rebuild and review the lockfile.

[BUILD.bazel](BUILD.bazel) gives ProjectSync and GraphBuild the same source list. With `qualification = "membership"`, changing a C# file reruns Build. Adding or removing a source, or editing a project file, also reruns contract preparation. To inspect the contract under `bazel-bin`, run `bazel build //:contract`.

The app and test targets select their assemblies by path. If you change the target framework, output path or assembly name, update those paths in `BUILD.bazel`. For authored imports or targets, change `qualification` to `"none"` and declare the additional inputs and mappings. The [web example](../catalog-web/BUILD.bazel) demonstrates Publish and locked NuGet packages.
