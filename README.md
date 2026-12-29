# MSBuild rules for Bazel

Build, test, and cache .NET project graphs with Bazel while keeping standard `.csproj` files and MSBuild SDK behavior.

- **Explicit inputs:** declare project sources in Bazel and generate the MSBuild contract during the build, or publish a reusable Starlark macro with [Sync](docs/api.md#sync).
- **Incremental reuse:** Bazel caches partition builds. An uncached action builds its full MSBuild graph.
- **Precise compiler inputs:** qualify SDK-selected DLLs, reuse compilation when those bytes match, and refresh runtime copies.
- **Declared toolchains:** use a downloaded or source-built SDK with an optional execution-runtime override.
- **Bazel tests and artifacts:** run executable, MTP, and VSTest tests; export layouts, packages, and published apps.

## Start here

For an existing SDK-style project, [register the SDK](docs/api.md#initialize-an-existing-project) with a reviewed checkout of the rules. These commands are available on `main` and postdate the 0.1.0 release. Projects with package references need a root `NuGet.Config` and network access for initialization.

| Task | Command |
|---|---|
| Check SDK prerequisites and [disk usage](docs/api.md#check-the-local-build-environment) | `bazel run @dotnet//:doctor -- --storage` |
| Initialize [one app or library](docs/api.md#initialize-an-existing-project) | `bazel run @rules_msbuild//:init` |
| Initialize [multiple projects](docs/api.md#multiple-applications) instead | `bazel run @rules_msbuild//:init -- --workspace` |
| Run a single app and its [tests](docs/api.md#tests) | `bazel run //:app` and `bazel test //:tests` |
| [Refresh discovered targets and locks](docs/api.md#refresh-a-workspace) | `bazel run //:update` |
| [Check an edit](docs/api.md#explain-an-incremental-build) or [time a build](docs/api.md#profile-a-build) | `bazel run //:explain` or `bazel build //:app --profile=trace.json` |

`init` writes `BUILD.bazel`, `graph.generated.bzl`, and `graph.generated.json` into your workspace. To keep generated graphs out of Git, declare `contract_only = True` in `BUILD.bazel` using [build-time contracts](docs/api.md#build-time-contracts) or [scoped project groups](docs/api.md#scoped-project-groups). For existing workspaces, run the diagnostic command before the build you want to investigate. See [upstream application and library results](docs/performance.md#upstream-onboarding-and-aspnet-core-build) for the required adaptations and remaining blockers.

See the [quick start](examples/quickstart/README.md) ([downloaded SDK](examples/quickstart/README.md#downloaded-sdk), [source-built SDK](examples/source-sdk-app/README.md)) for compilation. To run an app on a source-built runtime, use Bazel to build standalone CoreCLR for [.NET 10](examples/source-runtime-app/README.md) or [.NET 11](examples/standalone-runtime-11/README.md). Web apps can use [standalone ASP.NET Core 11](examples/standalone-aspnet-11/README.md) or the [full .NET 11 distribution](examples/source-runtime-11/README.md). Requires Bazelisk and OS .NET prerequisites. Pins: SDK **11.0.101**; Bazel **9.4.0**. Bazel downloads [pinned Native AOT helpers](docs/api.md#native-aot-tools) for supported execution hosts.

**Experimental 0.1.0** — [pin the release or a reviewed checkout](docs/api.md#pin-update-and-roll-back-the-rules). See [validated scope and limits](docs/support.md).

## Measured progress

On a scoped dotnet/runtime graph (**543 configurations / 481 compilations**), an independent Linux ARM64 worker recovered all build actions and nine cached test results in **14.15 s** (median of three runs). Separate correctness runs executed **118,952 tests (64 skips)** with tools, packages, and native prerequisites prepared. See [performance](docs/performance.md) for raw MSBuild comparisons, edit costs, and reproduction.

[Design](docs/design.md) · [API](docs/api.md) · [Support](docs/support.md) · [Contributing](CONTRIBUTING.md) · [Security](SECURITY.md) · [MIT license](LICENSE) · [Third-party notices](THIRD_PARTY_NOTICES.md)
