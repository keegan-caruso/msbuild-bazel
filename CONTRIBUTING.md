# Contributing

Use a focused branch/worktree. Keep rules generic, inputs explicit, and MSBuild SDK behavior intact. For behavioral changes, add small independent controls and report command, outcome, and limits in the PR description (update [support](docs/support.md) only when platform support or major limits change; do not append per-PR qualification logs or running performance updates). [AGENTS.md](AGENTS.md) is repo policy; GitHub Actions runs only `//tests/suites:fast_unit_tests` on pull requests targeting `main` and pushes to `main`. The single Ubuntu job has a five-minute timeout.

## Focused Bazel tests

Install Bazelisk (CI uses 1.31.0). From this checkout, run `bazelisk test //tests/suites:repo_checks`. Bazelisk reads `.bazelversion` and downloads Bazel 9.4.0. The first run needs network access unless downloads are cached.

For a Bazelisk binary outside PATH, substitute its absolute path for `bazelisk` in these commands. Contributor scripts prefer `RULES_MSBUILD_BAZEL`, then `RULES_MSBUILD_BAZELISK`, then `bazelisk` on PATH. Use absolute paths for overrides. Nested builds set `USE_BAZEL_VERSION` from the rules checkout’s `.bazelversion` unless a version was selected explicitly. For one-shot commands run `bazelisk --batch <command>`. Set `RULES_MSBUILD_BAZEL_MODE=batch` for scripts that launch Bazel.

Run a suite or target from the rules checkout on macOS or Linux. The unit and direct graph tests share the SDK pinned by `global.json` and locked xUnit archives. Bazel fetches both. No prior Release build or host Python is required.

Portable tooling and contributor suites also use Bazel-managed Python 3.15. Its launcher requires a C++ toolchain. Install Xcode Command Line Tools on macOS or a C++ compiler (`clang++`/`g++`) on Linux.

```sh
bazelisk test //tests/suites:fast_unit_tests --test_output=errors
bazelisk test //tests/suites:unit_tests --jobs=2 --local_test_jobs=1
bazelisk test //tests/suites:graph_controls --jobs=2 --local_test_jobs=1
bazelisk test //tests/suites:portable_tooling --jobs=2 --local_test_jobs=1
bazelisk test //tests/suites:contributor_tests --jobs=2 --local_test_jobs=1
bazelisk test //tests/suites:managed_SyncInputs --test_output=errors
```

The [C# project](tests/managed/ManagedTests.csproj) builds once. Each xUnit class has a `managed_<ClassName>` target and writes JUnit XML. Direct graph checks also keep their `graph_<name>` labels, such as `//tests/suites:graph_private_assets`. Add new classes and their input files in [managed.bzl](tests/suites/managed.bzl). When changing packages, update [the lockfile](tests/managed/packages.lock.json) and [the archive manifest](tests/managed/nuget.lock.json). For a fresh run add `--nocache_test_results`. See [coverage and limits](docs/support.md#bazel-test-suites).

## Checks

```sh
git diff --check
bazelisk test //tests/suites:repo_checks //tests/analysis:all --jobs=2 --local_test_jobs=1 --test_output=errors
bazelisk test //tests/integration:execution_requirements //tests/integration:sdk_repository --test_output=errors
```

`//tests/suites:repo_checks` covers shell syntax, tracked Starlark (`//tests/suites:starlark_lint`), owned .NET `-warnaserror` + `dotnet format` checks (`//tests/suites:dotnet_checks`), C# unit tests, portable tooling, and contributor controls (benchmarks, source SDK, SDK contracts, and host tooling). `//tests/integration:execution_requirements` and `//tests/integration:sdk_repository` validate action execution metadata, retired options, and SDK/runtime Bzlmod repositories in fresh workspaces. Use fresh fixture/report directories. Docs-only changes need link/path checks and `git diff --check`.

Bazel fetches the pinned Starlark tools. Run `bazelisk run //tests/suites:buildifier -- <args>` or `bazelisk run //tests/suites:buildozer -- <args>` from the checkout. `bazelisk test //tests/suites:toolchain_checks` verifies the toolchain manifest, the declared SDK and the running Bazel version.

### Standalone tools

Use `bazelisk run //tests/suites:dotnet -- --version` for the Bazel-managed .NET CLI. Use `--print-sdk-root` in place of `--version` to locate that SDK for standalone commands. Set `RULES_MSBUILD_DOTNET_ROOT` to use an existing SDK for host tools. Bazel toolchains still use declared inputs.

For graph acceptance on macOS or Linux, run the direct graph classes and nested Bazel consumers together. The native generator needs `cc` or an explicit `CC`. The protocol fixtures restore packages from NuGet.org. The launcher tests use Python 3 for a controlling terminal.

```sh
bazelisk test //tests/suites:acceptance --jobs=2 --local_test_jobs=1 --test_output=errors
```

On Windows, set `RULES_MSBUILD_DOTNET_ROOT` to a matching SDK and build Release outputs of the four tools. Run `bash scripts/test-managed.sh -class Observations` to build the standalone xUnit assembly with its locked packages. Then run `python tests/graph_build/acceptance.py NEW_DIRECTORY` to save the direct class reports and nested consumer logs. The five graph probes run via the Release integration assembly. Quickstart and package SDKs still use the physical-runfiles Bazel test wrapper. To compare the native protocol adapter, set `GRAPH_NATIVE_ADAPTER` to the expected absolute path of `ArtifactTools.exe`.

To verify an independently prepared worker, use a fresh parent directory and run the following from the checkout. The replay command deletes outputs declared by the contract and rebuilds them. Use a trusted contract and a disposable workspace. Omit `--seed` to compare with an existing build.

```sh
bazelisk build //tests/suites:GraphBuild
export RULES_MSBUILD_GRAPHBUILD="$PWD/bazel-bin/tests/suites/GraphBuild.tool/GraphBuild.dll"
work="$(mktemp -d)"
bash scripts/managed.sh tests/integration/Integration.csproj worker "$work/source" body
bash scripts/managed.sh tests/integration/Integration.csproj replay "$work/source" "$work/contract.json" "$work/rebuild.json" --seed
```

Calibrate a partition benchmark with `bazelisk run //tests/suites:dotnet -- run --file tests/graph_build/partition_profile.cs -- DIRECTORY [--edits FILE]`.

Host checks use `python3` by default. For standalone tooling, set `RULES_MSBUILD_PYTHON` to another Python 3 executable when needed, including `python.exe` on Windows.

## Linux on Apple silicon

Install Apple container, Python 3 and Bazelisk on the Mac. Build the ARM64 Debian 13 developer image, then run a fresh guest. The builder imports the OCI archive and records its digest in `.cache/apple-container/arm64/image.ref`. The runner uses that file by default. Set `RULES_MSBUILD_CONTAINER_IMAGE` for a different prebuilt image. Bazel fetches the declared SDK in the guest.

```sh
bash scripts/build-apple-container-image.sh
bash scripts/run-apple-container.sh bash -lc '
  flags=(--repo_env=CC=/usr/bin/clang-22 --test_env=CC=/usr/bin/clang-22 --jobs=2 --local_test_jobs=1 --test_output=errors)
  bazelisk test //tests/suites:repo_checks //tests/analysis:all "${flags[@]}" &&
  bazelisk test //tests/suites:acceptance "${flags[@]}"
'
```

The developer image uses Clang. Supply `CC` to both repository configuration and nested Bazel tests because `rules_cc` otherwise looks for GCC. A custom image must supply Bash, GNU tar, bsdtar, Python 3, Bazelisk and the SDK’s OS prerequisites. The downloaded SDK doctor checks the host platform without requiring an image manifest. The source SDK doctor checks Debian 13 ARM64 and verifies that `/etc/rules-msbuild-toolchain.json` matches the package lock.

The worker combines a Debian snapshot with the LLVM 22 channel for trixie. The LLVM index can change. After changing the snapshot or packages, run `bazelisk run @debian_trixie//:lock`, review the resolved versions and URLs, and update `msbuild/debian-trixie.sha256` with the SHA-256 of `containers/debian-trixie.lock.json`. Rebuild the image before running the source SDK doctor.

The disposable guest clears Apple Container’s default masked and read-only path lists so Bazel can mount `/proc` and `/sys` inside `linux-sandbox`. Use this runner with trusted builds. The runner copies a read-only source mount and saves reports in `artifacts/apple-container/run.*` (excluding checkout/build/download caches). Native runtime checks need driver-specific prerequisites.

## Integration tests

Run individual graph scenarios with `bazelisk test //tests/integration:graph_NAME --test_output=errors`.

| Checks | Values for `NAME` |
| --- | --- |
| Handwritten graph, synced Build and synced Publish | `consumer` |
| Task bindings, generators and tool replay | `tools`, `task_host`, `native_tools`, `mappings` |
| Executables, managed test packages and sharding with and without coverage | `executable_smoke`, `protocols`, `coverage` |
| Partition ownership, edit invalidation and Restore | `partitions`, `shared_restore`, `reference_inputs`, `independent_restore`, `deep` |
| Linux ARM64 metadata and prepared Restore | `forwarded_types`, `prepared`, `generated_restore`, `read_only_packages` |

Run design-time, executable and static Restore checks with `bazelisk test //tests/suites:direct_graphs`. Run the launcher and SDK host checks with `bazelisk test //tests/suites:graph_executable_launcher //tests/suites:source_sdk_host`. On Debian 13 ARM64, run `graph_paths`, `evaluation_transfer` and `evaluation_reuse` under `//tests/suites`. Set `GRAPH_PROJECT_COUNT` for longer `graph_paths` chains. The separate `//tests/suites:graph_framework` case requires `GRAPH_FRAMEWORK_PACKAGES` pointing to a NuGet cache containing Microsoft.NETFramework.ReferenceAssemblies and Microsoft.NETFramework.ReferenceAssemblies.net462 1.0.3. Use `--test_env=NAME=value` to set a test variable. Coverage reports, forwarded-type digests and prepared Restore logs go to Bazel test outputs.

Run one consumer with `bazelisk test //tests/integration:quickstart --test_output=errors`. The manual `//tests/integration:unix` suite includes the `external_projects`, `generated_package`, `package_locks` and `package_sdks` consumers. On Linux ARM64, `package_sdks` also checks prepared Restore. Use the qualified guest for this case. Set `RULES_MSBUILD_TEST_REPOSITORY_CACHE` to share downloaded archives across tests.

On the qualified Debian 13 ARM64 guest, `dynamic_sources` exercises flat and recursive globs. The `compiler_inputs`, `package_copies` and `il_sdk` tests each cover explicit and resolved inputs. The worker checks remain separate because `pack_publish_hooks` validates target order, `preparation` covers multi-root Restore and failure handling, `cached_sync` counts preparation actions across edits, and `restore_inputs` distinguishes producer content changes from layout changes.

Declare each case once in [BUILD.bazel](tests/integration/BUILD.bazel). The [integration macro](tests/integration/integration.bzl) uses `rules_bazel_integration_test` to supply the pinned Bazel binary and fixture. Use [steps](tests/integration/steps.bzl) for ordered edits and commands. For output comparisons, process control or structured assertions, add a method to the [shared C# runner](tests/integration/Scenario.cs) and register it in [Dispatch.cs](tests/integration/scenarios/Dispatch.cs). The runner extracts the rules archive beside an independent consumer and shuts down its private Bazel server on exit.

For manual Linux ARM64 [HTTP cache](docs/api.md#graph-caching) checks, choose `complete_remote`, `traversal_remote`, `notargets_remote` or `sdk_remote`. Use the corresponding uppercase prefix in place of `COMPLETE`. The SDK case uses the Worker fixture and needs `SDK_CACHE_NODES=2`. Supply a private writable cache endpoint and disable outer test result reuse.

```sh
COMPLETE_CACHE_PHASE=producer COMPLETE_CACHE_URL="$url" \
  bazelisk test //tests/integration:complete_remote --nocache_test_results --nozip_undeclared_test_outputs
```

Save `producer.json` from the test's `test.outputs` directory, then stop the producer. On a separate host run the same command with `COMPLETE_CACHE_PHASE=consumer` and `COMPLETE_CACHE_SEED` set to the absolute path of the copied file. The consumer disables uploads. The complete case also verifies host and workspace separation, fresh test execution, edit invalidation and recovery after a compiler error.

## Pull requests

Describe the problem, change, checks, and limits. Bug reports need a small reproducer, revision, command, SDK/Bazel versions, platform, and expected/actual results. Scrub logs before sharing; report vulnerabilities via [SECURITY.md](SECURITY.md). Keep SDKs, packages, build products, and raw reports out of Git. Contributions are [MIT licensed](LICENSE); preserve third-party notices.

## Source releases

Update the module version, `.bcr/metadata.json` and smoke dependency together. Run the fast unit tests, analysis tests, native helper comparison and downloaded-SDK quickstart. For Bazel or SDK updates repeat the affected platform and cache checks in [support](docs/support.md) before expanding the supported matrix.

Run `bazelisk test //tests/suites:release_bundle_test` to check source and registry contents and checksums. For a Native AOT release, `bazelisk test //tests/suites:native_tools_bundle_test` compares the archive with the published host tools and licenses. This manual test needs the host compiler, linker and Native AOT package feed.

From a clean checkout of the intended release commit, run `bazelisk build //tests/suites:release_bundle`. The output directory (`bazel-bin/tests/suites/release_bundle`) contains the deterministic source archive, the BCR registry archive (including the exact source digest), and `SHA256SUMS`. Before publishing, test a copy of the registry with its source URL pointing at the local archive. Build `//:layout` from a clean copy of `.bcr/smoke` with both [registry flags](docs/api.md#pin-update-and-roll-back-the-rules). Repeat the quickstart through the public asset URL after uploading both archives to the corresponding GitHub release. Keep existing assets unchanged. Submit new registry versions separately following the [BCR guidelines](https://github.com/bazelbuild/bazel-central-registry/blob/main/docs/README.md).
