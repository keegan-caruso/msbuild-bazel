# MSBuild rules for Bazel

Build, test, and cache .NET project graphs with Bazel while keeping standard `.csproj` files and MSBuild SDK behavior.

- **Explicit inputs:** sync evaluated projects into committed Bazel declarations.
- **Incremental reuse:** Bazel caches partition builds. An uncached action builds its full MSBuild graph.
- **Precise compiler inputs:** qualify SDK-selected DLLs, reuse compilation when those bytes match, and refresh runtime copies.
- **Declared toolchains:** use a downloaded SDK with an optional execution-runtime override.
- **Bazel tests and artifacts:** run executable, MTP, and VSTest tests; export layouts, packages, and published apps.

## Start here

See the [quick start](examples/quickstart/README.md). Requires Bazelisk and OS .NET prerequisites. Pins: SDK **11.0.100**; Bazel **9.3.3**.

**Experimental:** consume a pinned source checkout (no BCR or runner release; API may change). See [validated scope and limits](docs/support.md).

[Support](docs/support.md) · [Contributing](CONTRIBUTING.md) · [Security](SECURITY.md) · [MIT license](LICENSE) · [Third-party notices](THIRD_PARTY_NOTICES.md)
