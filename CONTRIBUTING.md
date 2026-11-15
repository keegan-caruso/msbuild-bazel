# Contributing

Use a focused branch/worktree. Keep rules generic, inputs explicit and MSBuild's
SDK behavior intact. For behavioral changes, add small independent controls and
record the command, outcome and limits in [support](docs/support.md). [AGENTS.md](AGENTS.md) is repository policy;
GitHub CI is manual and requires an explicit maintainer request.

## Checks

Setup acquires pinned contributor tools. Checks cover shell/Starlark/pins, owned
.NET formatting/warnings/unit tests, and rule contracts. Use fresh fixture/report
directories. Documentation-only changes need link/path checks and `git diff --check`.
Bazel 9.3.2 is the supported baseline. `USE_BAZEL_VERSION` explicitly overrides
the repository `.bazelversion` for experiments; other versions are unqualified. Use wrappers and explicit
`RULES_MSBUILD_BAZELISK` / `RULES_MSBUILD_DOTNET_ROOT` overrides; the latter selects
contributor tooling, not an application SDK repository.

## Pull requests

Describe the problem, change, checks and limits. Bug reports need a small reproducer,
revision, command, SDK/Bazel versions, platform and expected/actual results.
Review logs before sharing; report vulnerabilities through [SECURITY.md](SECURITY.md).
Keep SDKs, packages, build products and raw reports outside Git. Contributions are
[MIT licensed](LICENSE); preserve third-party notices.
