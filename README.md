# MSBuild rules for Bazel

Build, test, and cache .NET project graphs with Bazel while keeping standard `.csproj` files and MSBuild SDK behavior.

- **Explicit inputs:** sync evaluated projects into committed Bazel declarations.
- **Incremental reuse:** Bazel caches partition builds. An uncached action builds its full MSBuild graph.
- **Precise compiler inputs:** qualify SDK-selected DLLs, reuse compilation when those bytes match, and refresh runtime copies.
- **Declared toolchains:** use a downloaded SDK with an optional execution-runtime override.
- **Bazel tests and artifacts:** run executable, MTP, and VSTest tests; export layouts, packages, and published apps.

## Start here

For an existing package-free project, register the SDK and initialize the workspace with `bazel run @rules_msbuild//:init`. The generated application shortcut exposes app, test and publish targets. Use `bazel run //:explain` to compare builds around an edit.

**Experimental 0.1.0** — pin the release or a reviewed checkout. See [validated scope and limits](docs/support.md).

[Support](docs/support.md) · [Contributing](CONTRIBUTING.md) · [Security](SECURITY.md) · [MIT license](LICENSE) · [Third-party notices](THIRD_PARTY_NOTICES.md)
