# MSBuild rules for Bazel

Build, test, and cache .NET project graphs with Bazel while keeping standard `.csproj` files and MSBuild SDK behavior.

- **Explicit inputs:** sync evaluated projects into committed Bazel declarations.
- **Incremental reuse:** Bazel caches partition builds. An uncached action builds its full MSBuild graph.
- **Precise compiler inputs:** qualify SDK-selected DLLs, reuse compilation when those bytes match, and refresh runtime copies.
- **Declared toolchains:** use a downloaded or source-built SDK with an optional execution-runtime override.
- **Bazel tests and artifacts:** run executable, MTP, and VSTest tests; export layouts, packages, and published apps.

## Start here

For an existing package-free project, [register the SDK and initialize the workspace](docs/api.md#initialize-an-existing-project) with `bazel run @rules_msbuild//:init`. The generated [application shortcut](docs/api.md#application-shortcut) exposes app, test and publish targets. Use [`bazel run //:explain`](docs/api.md#explain-an-incremental-build) to compare builds around an edit.

See the [quick start](examples/quickstart/README.md) ([downloaded SDK](examples/quickstart/README.md#downloaded-sdk), [source-built SDK](examples/source-sdk-app/README.md)) for compilation. To run an app on a source-built runtime, use Bazel to build standalone CoreCLR for [.NET 10](examples/source-runtime-app/README.md) or [.NET 11](examples/standalone-runtime-11/README.md). Web apps can use [standalone ASP.NET Core 11](examples/standalone-aspnet-11/README.md) or the [full .NET 11 distribution](examples/source-runtime-11/README.md). Requires Bazelisk and OS .NET prerequisites. Pins: SDK **11.0.100**; Bazel **9.3.3**. Bazel downloads [pinned Native AOT helpers](docs/api.md#native-aot-tools) for supported execution hosts.

**Experimental 0.1.0** — [pin the release or a reviewed checkout](docs/api.md#pin-update-and-roll-back-the-rules). See [validated scope and limits](docs/support.md).

## Measured progress

On a scoped dotnet/runtime graph (**543 configurations / 481 compilations**), an independent Linux ARM64 worker recovered all build actions and nine cached test results in **14.15 s** (median of three runs). Separate correctness runs executed **118,952 tests (64 skips)** with tools, packages, and native prerequisites prepared. See [performance](docs/performance.md) for raw MSBuild comparisons, edit costs, and reproduction.

[Design](docs/design.md) · [API](docs/api.md) · [Support](docs/support.md) · [Contributing](CONTRIBUTING.md) · [Security](SECURITY.md) · [MIT license](LICENSE) · [Third-party notices](THIRD_PARTY_NOTICES.md)
