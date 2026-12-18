# Contributing

Use a focused branch/worktree. Keep rules generic, inputs explicit, and MSBuild SDK behavior intact. For behavioral changes, add small independent controls and record command, outcome, and limits in [support](docs/support.md). [AGENTS.md](AGENTS.md) is repo policy; GitHub Actions runs only `//tests/suites:fast_unit_tests` on pull requests targeting `main` and pushes to `main`. The single Ubuntu job has a five-minute timeout.

## Focused Bazel tests

```sh
bash scripts/bazel.sh test //tests/suites:fast_unit_tests --test_output=errors
bash scripts/bazel.sh test //tests/suites:unit_tests --jobs=2 --local_test_jobs=1
bash scripts/bazel.sh test //tests/suites:graph_controls --jobs=2 --local_test_jobs=1
bash scripts/bazel.sh test //tests/suites:portable_tooling --jobs=2 --local_test_jobs=1
bash scripts/bazel.sh test //tests/suites:contributor_tests --jobs=2 --local_test_jobs=1
bash scripts/bazel.sh test //tests/suites:managed_SyncInputs --test_output=errors
```

The [C# project](tests/managed/ManagedTests.csproj) builds once. Each xUnit class has a `managed_<ClassName>` target and writes JUnit XML. Add new classes and their input files in [managed.bzl](tests/suites/managed.bzl). When changing packages, update [the lockfile](tests/managed/packages.lock.json) and the archive hashes in [test_packages.bzl](tests/suites/test_packages.bzl). For a fresh run add `--nocache_test_results`. See [coverage and limits](docs/support.md).

## Checks

```sh
bash scripts/setup.sh
bash scripts/validation.sh common
bash scripts/validation.sh version
bash scripts/validation.sh acceptance /tmp/fresh-graph-acceptance
```

Setup acquires pinned contributor tools. Checks cover shell/Starlark/pins, owned .NET formatting/warnings/unit tests, and rule contracts. Use fresh fixture/report directories. Docs-only changes need link/path checks and `git diff --check`. Baseline: Bazel 9.3.3 (`USE_BAZEL_VERSION` overrides `.bazelversion` for experiments; other versions are unqualified). Use wrappers and explicit `RULES_MSBUILD_BAZELISK` / `RULES_MSBUILD_DOTNET_ROOT` overrides (the latter selects contributor tooling, not an application SDK repository).

## Pull requests

Describe the problem, change, checks, and limits. Bug reports need a small reproducer, revision, command, SDK/Bazel versions, platform, and expected/actual results. Scrub logs before sharing; report vulnerabilities via [SECURITY.md](SECURITY.md). Keep SDKs, packages, build products, and raw reports out of Git. Contributions are [MIT licensed](LICENSE); preserve third-party notices.

## Source releases

From the intended release commit, run `bash scripts/package-release.sh NEW_DIRECTORY`. This requires Git, Bash, tar and OpenSSL. The source archive contains tracked files at HEAD. The BCR archive contains the registry entry including the exact source digest. Before publishing, test a copy of the registry with its source URL pointing at the local archive. Build `//:layout` from a clean copy of `.bcr/smoke` with both registry flags. Repeat the quickstart through the public asset URL after uploading both archives to the corresponding GitHub release. Keep existing assets unchanged. Submit new registry versions separately following the [BCR guidelines](https://github.com/bazelbuild/bazel-central-registry/blob/main/docs/README.md).
