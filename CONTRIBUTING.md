# Contributing

Use a separate Git branch and worktree per change. Follow [AGENTS.md](AGENTS.md) for policy, scope, and documentation rules. GitHub Actions automatically runs `//tests/suites:fast_unit_tests` on PRs/pushes to `main` touching paths in [unit.yml](.github/workflows/unit.yml); update its path filter if the suite adds inputs outside those paths.

## Running tests

Install Bazelisk (CI uses 1.31.0; `.bazelversion` selects Bazel 9.4.0). If outside `PATH`, invoke by absolute path and set `RULES_MSBUILD_BAZELISK`.

```sh
bazelisk test //tests/suites:repo_checks //tests/analysis:all --jobs=2 --local_test_jobs=1 --test_output=errors
bazelisk test //tests/suites:integration_smoke --jobs=2 --local_test_jobs=1
bazelisk test //tests/integration:execution_requirements //tests/integration:sdk_repository --test_output=errors
bazelisk test //tests/suites:acceptance --jobs=2 --local_test_jobs=2 --test_output=errors
```

Use `--local_test_jobs=1` on memory-constrained hosts. Graph acceptance shares two disposable workspaces; run a single scenario label directly (e.g. `//tests/integration:graph_protocols`) for a fresh workspace.

| Command | Covers |
| --- | --- |
| `bazelisk test //tests/suites:fast_unit_tests` | Fast managed unit tests (automatic GitHub CI) |
| `bazelisk test //tests/suites:unit_tests` | Full managed xUnit suite (`managed_<ClassName>`) |
| `bazelisk test //tests/suites:graph_controls` | Direct MSBuild graph checks |
| `bazelisk test //tests/integration:source_globs` | Sync invalidation, source edits, workspace tests, and Publish |
| `bazelisk run //tests/suites:buildifier -- <args>` | Format Starlark files |
| `bazelisk run //tests/suites:dotnet -- --version` | Bazel-managed .NET CLI (`--print-sdk-root` prints SDK path) |

To check install, upgrade and rollback of a pinned Git source dependency, use fresh paths for both the workspace and disk cache. The probe analyzes a graph and checks cache reuse with a synthetic revision marker.

```bash
bash scripts/managed.sh tests/graph_build/Cache/Cache.csproj source-distribution \
  "$work/lifecycle" --disk-cache "$work/cache" --bazel "$(command -v bazelisk)"
```

On Windows, the managed test script needs a runfiles tree to locate the SDK and test assemblies. With Git Bash available to Bazel and permission to create symlinks, run this from PowerShell.

```powershell
bazelisk --windows_enable_symlinks test --enable_runfiles //tests/suites:managed_NuGetUpdate
```

For Windows standalone acceptance, set `RULES_MSBUILD_DOTNET_ROOT`, build Release tools, run `bash scripts/test-managed.sh -class Observations`, then `bash tests/graph_build/acceptance.sh NEW_DIR`.

## Linux on Apple silicon

Worker images and Apple Container scripts live in the [private source repository](https://github.com/keegan-caruso/msbuild-bazel-source/blob/main/CONTRIBUTING.md#linux-on-apple-silicon). Core tests run directly with Bazelisk on supported hosts.

## Pull requests and releases

- **PRs:** Describe problem, change, validation commands/results, and limits. Keep SDKs, packages, build outputs, and raw reports out of Git.
- **Security:** See [SECURITY.md](SECURITY.md).
- **Source releases:** Update `MODULE.bazel`, `.bcr/metadata.json`, and `.bcr/smoke`, then run `bazelisk test //tests/suites:release_bundle_test` and `bazelisk build //tests/suites:release_bundle`.
