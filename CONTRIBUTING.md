# Contributing

Use a separate Git branch and worktree per change. Keep rules generic, inputs explicit, and MSBuild SDK behavior intact. Report validation commands, results, and limits in the PR description — update [docs/support.md](docs/support.md) only when platform support or major limits change, and do not append per-PR qualification logs or running performance updates. See [AGENTS.md](AGENTS.md) for repository policy.

GitHub Actions runs `//tests/suites:fast_unit_tests` on PRs and pushes to `main` that change [the workflow’s listed inputs](.github/workflows/unit.yml). Update the path filter when the suite gains a dependency outside those paths.

## Running tests

Install Bazelisk (CI uses 1.31.0; `.bazelversion` selects Bazel 9.4.0). If Bazelisk is outside `PATH`, invoke it by absolute path and set `RULES_MSBUILD_BAZELISK`.

```sh
# Fast checks: Starlark lint, shell syntax, .NET format/warnings, unit tests, analysis
bazelisk test //tests/suites:repo_checks //tests/analysis:all --jobs=2 --local_test_jobs=1 --test_output=errors

# Quickstart projects, design-time build and launchers without nested Bazel
bazelisk test //tests/suites:integration_smoke --jobs=2 --local_test_jobs=1

# Execution requirements and SDK repository contracts
bazelisk test //tests/integration:execution_requirements //tests/integration:sdk_repository --test_output=errors

# Full graph acceptance (direct graph classes + nested consumers)
bazelisk test //tests/suites:acceptance --jobs=2 --local_test_jobs=2 --test_output=errors
```

Use `--local_test_jobs=1` on memory-constrained hosts. The smoke suite uses the pinned SDK in the current checkout. Run `//tests/integration:source_globs` when changing consumer setup or incremental build behavior.

Graph acceptance shares two disposable Bazel workspaces across its nested scenarios. To reproduce a single scenario in a fresh workspace, run its label directly, for example `bazelisk test //tests/integration:graph_protocols`.

### Targeted suites

| Command | Covers |
| --- | --- |
| `bazelisk test //tests/suites:fast_unit_tests` | Fast managed unit tests (automatic GitHub CI) |
| `bazelisk test //tests/suites:unit_tests` | Full managed xUnit suite (`managed_<ClassName>`) |
| `bazelisk test //tests/suites:graph_controls` | Direct MSBuild graph checks |
| `bazelisk test //tests/integration:source_globs` | Sync invalidation, source edits, workspace tests and Publish in a temporary consumer |
| `bazelisk run //tests/suites:buildifier -- <args>` | Format Starlark files |
| `bazelisk run //tests/suites:dotnet -- --version` | Bazel-managed .NET CLI (`--print-sdk-root` prints the SDK path) |

For standalone Windows acceptance, set `RULES_MSBUILD_DOTNET_ROOT`, build Release outputs of the managed tools, run `bash scripts/test-managed.sh -class Observations`, and run `bash tests/graph_build/acceptance.sh NEW_DIR`.

## Linux on Apple silicon

Apple Container defaults to Debian 13 ARM64. For x64 with Rosetta, export `RULES_MSBUILD_CONTAINER_ARCH=amd64` before running both scripts. Each architecture has its own image pin.

```sh
bash scripts/build-apple-container-image.sh
bash scripts/run-apple-container.sh bash -lc '
  flags=(--repo_env=CC=/usr/bin/clang-22 --test_env=CC=/usr/bin/clang-22 --jobs=2 --local_test_jobs=1 --test_output=errors)
  bazelisk test //tests/suites:repo_checks //tests/analysis:all "${flags[@]}" &&
  bazelisk test //tests/suites:acceptance "${flags[@]}"
'
```

The default `full` image supports VMR builds and SOS. For a smaller guest, set `RULES_MSBUILD_CONTAINER_VARIANT` to `managed` for downloaded SDK projects or `native` for standalone runtime builds. Use the same value for both scripts. Each variant has its own digest pin.

The build script loads missing blobs directly into Apple Container when available and falls back to `container image load`. To export a tagged archive separately, build the developer image's `_tar` target, for example `//containers:apple_container_dev_tar` with `--platforms=//containers:linux_arm64`. Worker targets produce a manifest and configuration by default. Add `--output_groups=oci_layout` for a complete OCI directory.

```sh
export RULES_MSBUILD_CONTAINER_VARIANT=managed
bash scripts/build-apple-container-image.sh
bash scripts/run-apple-container.sh bash -ec '
  cp -R examples/quickstart /my-app
  ln -s /workspace /msbuild-bazel
  cd /my-app
  bazelisk run //:app
  bazelisk test //:tests
'
```

[MODULE.bazel](MODULE.bazel) pins a signed Debian snapshot for `rules_distroless` and Linux LLVM for `toolchains_llvm`. Building a native or full image downloads the selected architecture’s LLVM archive (roughly 2 GiB, over 10 GiB unpacked). The image includes selected tools and Clang resources. LLDB and its Python bindings come from Debian.

To update the worker, change the pins in `MODULE.bazel` and the corresponding package selections in [containers](containers/). For LLVM updates, check the release license hash and the expected Clang version in the native build scripts. Resolving a new Debian snapshot requires `sqv` or GnuPG (`gpg` and `gpgv`), plus `xz` and `gzip`.

```sh
bazelisk build //containers:worker_inventory &&
  shasum -a 256 bazel-bin/containers/worker-manifest.json | cut -d' ' -f1 > msbuild/debian-trixie.sha256
```

Review the generated manifest and commit the updated `MODULE.bazel.lock` and worker digest. Rebuild native and source images so their embedded manifest matches the action pin.

## Pull requests and releases

- **PRs:** Describe the problem, change, validation commands/results, and limits. For docs-only changes, check local links/anchors and `git diff --check`. Keep SDKs, packages, build outputs, and raw reports out of Git.
- **Security:** Report vulnerabilities via [SECURITY.md](SECURITY.md).
- **Source releases:** Update `MODULE.bazel`, `.bcr/metadata.json`, and `.bcr/smoke`, then verify with `bazelisk test //tests/suites:release_bundle_test` and `bazelisk build //tests/suites:release_bundle` (plus `//tests/suites:native_tools_bundle_test` for Native AOT tool releases).
