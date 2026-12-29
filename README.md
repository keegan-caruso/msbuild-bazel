# MSBuild rules for Bazel

Build, test, and cache .NET project graphs with Bazel while keeping standard `.csproj` files and MSBuild SDK behavior.

- **Explicit inputs:** declare project sources in Bazel and generate the MSBuild contract during the build, or publish a reusable Starlark macro with Sync.
- **Incremental reuse:** Bazel caches partition builds. An uncached action builds its full MSBuild graph.
- **Precise compiler inputs:** qualify SDK-selected DLLs, reuse compilation when those bytes match, and refresh runtime copies.
- **Declared toolchains:** use a downloaded SDK with an optional execution-runtime override.
- **Bazel tests and artifacts:** run executable, MTP, and VSTest tests; export layouts, packages, and published apps.

## Start here

For an existing SDK-style project, register the SDK with a reviewed checkout of the rules. These commands are available on `main` and postdate the 0.1.0 release. Projects with package references need a root `NuGet.Config` and network access for initialization.

| Task | Command |
|---|---|
| Check SDK prerequisites and disk usage | `bazel run @dotnet//:doctor -- --storage` |
| Initialize one app or library | `bazel run @rules_msbuild//:init` |
| Initialize multiple projects instead | `bazel run @rules_msbuild//:init -- --workspace` |
| Run a single app and its tests | `bazel run //:app` and `bazel test //:tests` |
| Refresh discovered targets and locks | `bazel run //:update` |
| Check an edit or time a build | `bazel run //:explain` or `bazel build //:app --profile=trace.json` |

`init` writes `BUILD.bazel`, `graph.generated.bzl`, and `graph.generated.json` into your workspace. To keep generated graphs out of Git, declare `contract_only = True` in `BUILD.bazel` using build-time contracts or scoped project groups. For existing workspaces, run the diagnostic command before the build you want to investigate. See [application support](docs/support.md) for the required adaptations and remaining blockers.

**Experimental 0.1.0** — pin the release or a reviewed checkout. See [validated scope and limits](docs/support.md).

[Support](docs/support.md) · [Contributing](CONTRIBUTING.md) · [Security](SECURITY.md) · [MIT license](LICENSE) · [Third-party notices](THIRD_PARTY_NOTICES.md)
