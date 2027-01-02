# rules_msbuild

Build, test, and cache .NET project graphs with Bazel while keeping standard SDK-style `.csproj` files and MSBuild behavior.

- **Explicit inputs, Bazel caching:** Bazel owns action inputs, toolchains, caching, and tests; MSBuild runs fresh graphs per action.
- **Incremental builds:** Split compilation across `msbuild_project_group` targets or `partitions` and reuse unchanged reference assemblies.
- **Declared toolchains:** Pin downloaded .NET SDKs/runtimes via Bzlmod, or use the [private source extension](https://github.com/keegan-caruso/msbuild-bazel-source) for .NET 11 SDKs and standalone runtimes.
- **First-class testing:** Run executable, MTP, and VSTest suites with sharding and Coverlet LCOV coverage.

## Quick start

Requires [Bazelisk](https://github.com/bazelbuild/bazelisk) (Bazel **9.4.0**, .NET SDK **11.0.101**).

1. Register `rules_msbuild` and a .NET SDK in `MODULE.bazel`:

   ```starlark
   bazel_dep(name = "rules_msbuild", version = "0.0.0")
   git_override(
       module_name = "rules_msbuild",
       remote = "https://github.com/keegan-caruso/msbuild-bazel.git",
       commit = "REPLACE_WITH_REVIEWED_COMMIT",
   )

   dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
   dotnet.sdk(version = "11.0.101")
   ```

2. Initialize an existing `.csproj` workspace (or try [examples/quickstart](examples/quickstart/README.md)):

   ```sh
   bazel run @rules_msbuild//:init
   ```

3. Build, run, and test:

   ```sh
   bazel run //:app
   bazel test //:tests
   ```

## Documentation

- [Getting started](docs/getting-started.md) — installation, workspace init, NuGet locks, and build-time contracts
- [Gazelle](gazelle/README.md) — generate root or per-project BUILD files for a C# workspace
- [Concepts](docs/concepts.md) — Bazel/MSBuild ownership, contracts, incremental groups & partitions, Restore caching
- [API reference](docs/reference.md) — Bzlmod extensions, BUILD rules, providers, and build flags
- [Advanced workflows](docs/advanced.md) — source-built SDKs & runtimes, custom mappings, C++/CLI, editors, remote execution
- [Support and limits](docs/support.md) — platform matrix, pins, qualified SDKs, and known limits
- [Examples](examples/quickstart/README.md) — quickstart, web/NuGet and editor export

## Contributing and community

- [Contributing](CONTRIBUTING.md) · [Security](SECURITY.md) · [MIT License](LICENSE) · [Third-party notices](THIRD_PARTY_NOTICES.md)
