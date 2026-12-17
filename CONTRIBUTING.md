# Contributing

Use a focused branch/worktree. Keep rules generic, inputs explicit, and MSBuild SDK behavior intact. For behavioral changes, add small independent controls and record command, outcome, and limits in [support](docs/support.md) or [performance](docs/performance.md). [AGENTS.md](AGENTS.md) is repo policy; GitHub CI is manual and requires explicit maintainer request.

## Focused Bazel tests

After setup, run one suite or one target on macOS or Linux. The first invocation downloads the declared Python 3.14 toolchain and the SDK pinned by `global.json` as needed. Bazel also needs a C++ toolchain to analyze the Python launcher. Install Xcode Command Line Tools on macOS or `g++` on Ubuntu. No prior Release build is required.

```sh
bash scripts/bazel.sh test //tests/suites:unit_tests --jobs=2 --local_test_jobs=1
bash scripts/bazel.sh test //tests/suites:graph_controls --jobs=2 --local_test_jobs=1
bash scripts/bazel.sh test //tests/suites:portable_tooling --jobs=2 --local_test_jobs=1
bash scripts/bazel.sh test //tests/suites:contributor_tests --jobs=2 --local_test_jobs=1
bash scripts/bazel.sh test //tests/suites:graph_compiler_references --test_output=errors
```

The unit suite runs one target per ProjectSync or ArtifactTools module. Graph controls run one target per standalone fixture. Portable tooling includes runtime CI measurement with a loopback server. The contributor suite combines `source_sdk_tests`, `bootstrap_tests`, `ci_tests` and `code_style_tests`. For a fresh run add `--nocache_test_results`. See [coverage and limits](docs/support.md#bazel-test-suites).

## Checks

```sh
bash scripts/setup.sh
bash scripts/check.sh
bash scripts/validation.sh common
bash scripts/check-analysis.sh
bash scripts/bazel.sh test //tests/integration:quickstart --test_output=errors
python3 tests/graph_build/acceptance.py /tmp/fresh-graph-acceptance
```

Setup acquires pinned contributor tools. Checks cover shell/Starlark/pins, owned .NET formatting/warnings/unit tests, and rule contracts. Use fresh fixture/report directories. Docs-only changes need link/path checks and `git diff --check`. Baseline: Bazel 9.3.3 (`USE_BAZEL_VERSION` overrides `.bazelversion` for experiments; other versions are unqualified). Use wrappers and explicit `RULES_MSBUILD_BAZELISK` / `RULES_MSBUILD_DOTNET_ROOT` overrides (the latter selects contributor tooling, not an application SDK repository).

On macOS and Linux, `bash scripts/validation.sh common` runs the source SDK, bootstrap and CI dispatch controls with Bazel, runs benchmark checks with Python, then calls `scripts/check-dotnet.sh`. That script builds and formats the tools, discovers host checks in `tests/host_tooling` and runs the unit, code-style and portable tooling suites with Bazel. Graph acceptance groups ten Bazel targets into `graph.log` and runs six nested-build probes and quickstart separately. Windows retains standalone discovery and graph execution.

Host checks use `python3` by default. Set `RULES_MSBUILD_PYTHON` to another Python 3 executable when needed, including `python.exe` on Windows.

## Linux on Apple silicon

```sh
bash scripts/build-apple-container-image.sh
export RULES_MSBUILD_CONTAINER_IMAGE="$(cat .cache/apple-container/arm64/image.ref)"
bash scripts/run-apple-container.sh bash -lc '
  bash scripts/check-dotnet.sh &&
  python3 tests/graph_build/acceptance.py /evidence/acceptance
'
```

The disposable runner copies a read-only source mount and saves reports in `artifacts/apple-container/run.*` (excluding checkout/build/download caches). Native tests use `rules_bazel_integration_test`, private fixtures, and the pinned Bazel version. Linux stable-path tests require a namespace-enabled Ubuntu environment. Edit tests use a private loopback HTTP cache unless a fixture selects an explicit endpoint. `RULES_MSBUILD_TEST_REPOSITORY_CACHE` shares verified archives across tests. Native runtime checks need driver-specific prerequisites. See [cache configuration](docs/api.md#graph-caching) for HTTP AC/CAS.

## Pull requests

Describe the problem, change, checks, and limits. Bug reports need a small reproducer, revision, command, SDK/Bazel versions, platform, and expected/actual results. Scrub logs before sharing; report vulnerabilities via [SECURITY.md](SECURITY.md). Keep SDKs, packages, build products, and raw reports out of Git. Contributions are [MIT licensed](LICENSE); preserve third-party notices.
