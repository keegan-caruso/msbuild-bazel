# MSBuild rules for Bazel

Build, test and cache .NET project graphs with Bazel, keeping normal `.csproj`
files and MSBuild's SDK behavior.

- **Explicit inputs:** sync evaluated projects into committed Bazel declarations.
- **Precise compiler inputs:** qualify the DLLs the SDK actually selects, reuse
  compilation when those bytes stay unchanged, and refresh runtime copies.
- **Declared toolchains:** use a downloaded SDK or one produced by your source
  build, with an optional execution-runtime override.
- **Bazel tests and artifacts:** run executable, MTP and VSTest tests; export
  layouts, packages and published apps.

## Start here

See the [quick start](examples/quickstart/README.md).
Requires Bazelisk and OS .NET prerequisites. Pins: SDK **10.0.400**;
Bazel **8.8.0 / 9.3.0** (default).

**Experimental:** consume a pinned source checkout. No BCR or runner release;
the API may change. See [validated scope and limits](docs/support.md).

[Support](docs/support.md) ·
[Contributing](CONTRIBUTING.md) · [Security](SECURITY.md) ·
[MIT license](LICENSE) · [Third-party notices](THIRD_PARTY_NOTICES.md)
