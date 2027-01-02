# Quick start

Minimal three-project app graph (app, library, executable test; no NuGet packages) using build-time contracts (`msbuild_contract`) and the SDK pinned in [global.json](global.json) (`11.0.101`). For Razor, Publish, and locked NuGet packages, see [catalog-web](../catalog-web/README.md).

```sh
cp -R msbuild-bazel/examples/quickstart my-app
cd my-app
bazel run //:app
bazel test //:tests
```

Add `"win-arm64"` to `platforms` in [MODULE.bazel](MODULE.bazel) for Windows ARM64. Commit `MODULE.bazel.lock` and `global.json` together. For a source-built SDK on Debian 13, see [source-sdk-app](https://github.com/keegan-caruso/msbuild-bazel-source/tree/main/examples/source-sdk-app).
