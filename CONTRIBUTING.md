# Contributing

Use a focused branch/worktree. Keep rules generic, inputs explicit, and MSBuild SDK behavior intact. For behavioral changes, add small independent controls and record command, outcome, and limits in [support](docs/support.md) or [performance](docs/performance.md). [AGENTS.md](AGENTS.md) is repo policy; GitHub Actions runs only `//tests/suites:fast_unit_tests` on pull requests targeting `main` and pushes to `main`. The single Ubuntu job has a five-minute timeout.

## Focused Bazel tests

Install Bazelisk (CI uses 1.29.0). From this checkout, run `bazelisk test //tests/suites:repo_checks`. Bazelisk reads `.bazelversion` and downloads Bazel 9.3.3. The first run needs network access unless downloads are cached.

The launcher in `scripts/bazel.sh` keeps the caller’s workspace and uses the rules checkout’s pin even in generated workspaces. It tries `RULES_MSBUILD_BAZEL`, then `RULES_MSBUILD_BAZELISK`, then `bazelisk` on PATH. Set overrides to absolute executable paths. Use `USE_BAZEL_VERSION` for experiments. Direct calls and the launcher share Bazelisk’s default cache unless you set `BAZELISK_HOME`.

Run a suite or target from the rules checkout on macOS or Linux. The unit and direct graph tests share the SDK pinned by `global.json` and locked xUnit archives. Bazel fetches both. No prior Release build or host Python is required.

Portable tooling and contributor suites also use Bazel-managed Python 3.14. Its launcher requires a C++ toolchain. Install Xcode Command Line Tools on macOS or `g++` on Ubuntu.

```sh
bash scripts/bazel.sh test //tests/suites:fast_unit_tests --test_output=errors
bash scripts/bazel.sh test //tests/suites:unit_tests --jobs=2 --local_test_jobs=1
bash scripts/bazel.sh test //tests/suites:graph_controls --jobs=2 --local_test_jobs=1
bash scripts/bazel.sh test //tests/suites:portable_tooling --jobs=2 --local_test_jobs=1
bash scripts/bazel.sh test //tests/suites:contributor_tests --jobs=2 --local_test_jobs=1
bash scripts/bazel.sh test //tests/suites:managed_SyncInputs --test_output=errors
```

The [C# project](tests/managed/ManagedTests.csproj) builds once. Each xUnit class has a `managed_<ClassName>` target and writes JUnit XML. Direct graph checks also keep their `graph_<name>` labels, such as `//tests/suites:graph_private_assets`. Add new classes and their input files in [managed.bzl](tests/suites/managed.bzl). When changing packages, update [the lockfile](tests/managed/packages.lock.json) and [the archive manifest](tests/managed/nuget.lock.json). For a fresh run add `--nocache_test_results`. See [coverage and limits](docs/support.md#bazel-test-suites).

## Checks

```sh
git diff --check
bash scripts/bazel.sh test //tests/suites:repo_checks //tests/analysis:all --jobs=2 --local_test_jobs=1 --test_output=errors
bash scripts/bazel.sh test //tests/integration:execution_requirements //tests/integration:sdk_repository --test_output=errors
```

`//tests/suites:repo_checks` covers shell syntax, tracked Starlark (`//tests/suites:starlark_lint`), owned .NET `-warnaserror` + `dotnet format` checks (`//tests/suites:dotnet_checks`), C# unit tests, portable tooling, and contributor controls (benchmarks, source SDK, SDK contracts, and host tooling). `//tests/integration:execution_requirements` and `//tests/integration:sdk_repository` validate action execution metadata, retired options, and SDK/runtime Bzlmod repositories in fresh workspaces. Use fresh fixture/report directories. Docs-only changes need link/path checks and `git diff --check`.

Bazel fetches the pinned Starlark tools. Run `bash scripts/bazel.sh run //tests/suites:buildifier -- <args>` or `bash scripts/bazel.sh run //tests/suites:buildozer -- <args>` from the checkout. `Tooling <repository> check` verifies the toolchain manifest and SDK and Bazel versions.

### Standalone tools

Use `bash scripts/bazel.sh run //tests/suites:dotnet -- --version` for the Bazel-managed .NET CLI. Use `--print-sdk-root` in place of `--version` to locate that SDK for standalone commands. Set `RULES_MSBUILD_DOTNET_ROOT` to use an existing SDK for host tools. Bazel toolchains still use declared inputs.

For graph acceptance on macOS or Linux, build the runner and supply the host tools to the nested fixtures.

```sh
RULES_MSBUILD_DOTNET_ROOT="$(bash scripts/bazel.sh run //tests/suites:dotnet -- --print-sdk-root)"
export RULES_MSBUILD_DOTNET_ROOT
export RULES_MSBUILD_BAZEL="$PWD/scripts/bazel.sh"
bash scripts/bazel.sh build //tests/suites:GraphBuild
export RULES_MSBUILD_GRAPHBUILD="$PWD/bazel-bin/tests/suites/GraphBuild.tool/GraphBuild.dll"
python3 tests/graph_build/acceptance.py /tmp/fresh-graph-acceptance
```

On Windows without the Bazel dev suite, set `RULES_MSBUILD_DOTNET_ROOT` to a matching SDK and run [the standalone xUnit runner](scripts/test-managed.sh) after building Release outputs of the four tools (requires NuGet access or already cached locked packages). For example, `bash scripts/test-managed.sh -class Observations` builds the Release test assembly and runs one class. Run this before Windows graph acceptance, which invokes `tests/managed/bin/Release/net11.0/ManagedTests.dll` directly.

Calibrate a partition benchmark with `bash scripts/bazel.sh run //tests/suites:dotnet -- run --file tests/graph_build/partition_profile.cs -- DIRECTORY [--edits FILE]`.

Host checks use `python3` by default. For standalone tooling, set `RULES_MSBUILD_PYTHON` to another Python 3 executable when needed, including `python.exe` on Windows.

## Linux on Apple silicon

Install Apple container, Python 3 and Bazelisk on the Mac. The image builder uses Bazel to verify the Linux Bazelisk and SDK archives against `scripts/toolchains.json`. For a fresh Ubuntu guest omit both image variables. The host stages only Linux Bazelisk and the guest can fetch the SDK through Bazel.

```sh
bash scripts/build-apple-container-image.sh
export RULES_MSBUILD_CONTAINER_IMAGE="$(cat .cache/apple-container/arm64/image.ref)"
export RULES_MSBUILD_CONTAINER_PREBUILT=1
bash scripts/run-apple-container.sh bash -lc '
  bash scripts/bazel.sh test //tests/suites:repo_checks //tests/analysis:all --jobs=2 --local_test_jobs=1 --test_output=errors &&
  bash scripts/bazel.sh build //tests/suites:GraphBuild &&
  RULES_MSBUILD_GRAPHBUILD="$PWD/bazel-bin/tests/suites/GraphBuild.tool/GraphBuild.dll" python3 tests/graph_build/acceptance.py /evidence/acceptance
'
```

The runtime demo and source-runtime image builders use the same verified Linux inputs. A custom image needs `bazelisk` on PATH or `RULES_MSBUILD_BAZELISK`. For offline preparation also provide `RULES_MSBUILD_DOTNET_ROOT`.

The disposable runner copies a read-only source mount and saves reports in `artifacts/apple-container/run.*` (excluding checkout/build/download caches). Native runtime checks need driver-specific prerequisites.

## Integration tests

Run one consumer with `bash scripts/bazel.sh test //tests/integration:quickstart --test_output=errors`. The manual `//tests/integration:unix` suite includes the `design_time`, `external_projects`, `generated_package`, `package_locks` and `package_sdks` consumers. The `prepared_package_sdks` case requires the qualified Linux ARM64 guest. Linux stable-path tests require a namespace-enabled guest. Set `RULES_MSBUILD_TEST_REPOSITORY_CACHE` to share downloaded archives across tests.

Declare each case once in [BUILD.bazel](tests/integration/BUILD.bazel). The [integration macro](tests/integration/integration.bzl) uses `rules_bazel_integration_test` to supply the pinned Bazel binary and fixture. Use [steps](tests/integration/steps.bzl) for ordered edits and commands. For output comparisons, process control or structured assertions, add a method to the [shared C# runner](tests/integration/Scenario.cs) and register it in [Dispatch.cs](tests/integration/scenarios/Dispatch.cs). The runner extracts the rules archive beside an independent consumer and shuts down its private Bazel server on exit.

For manual Linux ARM64 [HTTP cache](docs/api.md#graph-caching) checks, choose `complete_remote`, `traversal_remote`, `notargets_remote` or `sdk_remote`. Use the corresponding uppercase prefix in place of `COMPLETE`. The SDK case uses the Worker fixture and needs `SDK_CACHE_NODES=2`. Supply a private writable cache endpoint and disable outer test result reuse.

```sh
COMPLETE_CACHE_PHASE=producer COMPLETE_CACHE_URL="$url" \
  bash scripts/bazel.sh test //tests/integration:complete_remote --nocache_test_results --nozip_undeclared_test_outputs
```

Save `producer.json` from the test's `test.outputs` directory, then stop the producer. On a separate host run the same command with `COMPLETE_CACHE_PHASE=consumer` and `COMPLETE_CACHE_SEED` set to the absolute path of the copied file. The consumer disables uploads. The complete case also verifies host and workspace separation, fresh test execution, edit invalidation and recovery after a compiler error.

## Pull requests

Describe the problem, change, checks, and limits. Bug reports need a small reproducer, revision, command, SDK/Bazel versions, platform, and expected/actual results. Scrub logs before sharing; report vulnerabilities via [SECURITY.md](SECURITY.md). Keep SDKs, packages, build products, and raw reports out of Git. Contributions are [MIT licensed](LICENSE); preserve third-party notices.

## Source releases

Update the module version, `.bcr/metadata.json` and smoke dependency together. Run the fast unit tests, analysis tests, native helper comparison and downloaded-SDK quickstart. For Bazel or SDK updates repeat the affected platform and cache checks in [support](docs/support.md) before expanding the supported matrix.

From a clean checkout of the intended release commit, run `bash scripts/bazel.sh build //tests/suites:release_bundle`. The output directory (`bazel-bin/tests/suites/release_bundle`) contains the deterministic source archive, the BCR registry archive (including the exact source digest), and `SHA256SUMS`. Before publishing, test a copy of the registry with its source URL pointing at the local archive. Build `//:layout` from a clean copy of `.bcr/smoke` with both [registry flags](docs/api.md#pin-update-and-roll-back-the-rules). Repeat the quickstart through the public asset URL after uploading both archives to the corresponding GitHub release. Keep existing assets unchanged. Submit new registry versions separately following the [BCR guidelines](https://github.com/bazelbuild/bazel-central-registry/blob/main/docs/README.md).
