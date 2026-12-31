# Quick start

Minimal three-project app graph (app, library, executable test; no NuGet packages) using build-time contracts (`msbuild_contract`). Requires Bazelisk and OS .NET prerequisites. For Razor, Publish, and locked NuGet packages, see [catalog-web](../catalog-web/README.md).

## Downloaded SDK

```sh
cp -R msbuild-bazel/examples/quickstart my-app
cd my-app
bazel run //:app
bazel test //:tests
```

Prints `Hello from MSBuild and Bazel` using the SDK pinned in [global.json](global.json) (`11.0.101`) via [MODULE.bazel](MODULE.bazel). On Windows x64, run from Git Bash (add `"win-arm64"` to `platforms` for Windows ARM64). Commit `MODULE.bazel.lock` and `global.json` together.

[BUILD.bazel](BUILD.bazel) uses `msbuild_contract(..., qualification = "membership")` so C# body edits rerun only `//:graph`, while file additions/removals or `.csproj` edits refresh `//:contract`.
