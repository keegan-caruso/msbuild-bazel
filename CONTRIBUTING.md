# Contributing

Create a focused branch/worktree. Keep rules generic, inputs explicit and MSBuild's
SDK behavior intact. Add small independent controls for behavioral changes; record
the command, outcome and limits in [support](docs/support.md).
Use [AGENTS.md](AGENTS.md) for repository policy. GitHub CI is manual-only and requires
an explicit maintainer request.

## Checks

Setup acquires pinned contributor tools. Check shell/Starlark/pins with `check.sh`,
owned .NET formatting/warnings/unit tests with `check-dotnet.sh`, and rule contracts
with `check-analysis.sh`. Use fresh fixture/report directories; documentation-only
changes need link/path checks and `git diff --check`, not builds.
`USE_BAZEL_VERSION=8.8.0` selects the other baseline. Use wrappers and explicit
`RULES_MSBUILD_BAZELISK` / `RULES_MSBUILD_DOTNET_ROOT` overrides instead of PATH changes.
The latter selects contributor tooling, not an application SDK repository.

## Pull requests

Include the problem, change, relevant checks and remaining limits. Bugs need a small
reproducer plus command, revision, SDK/Bazel versions, OS/architecture and expected/
actual results. Review logs before sharing; use [SECURITY.md](SECURITY.md) for vulnerabilities.
Keep SDKs, packages, build products and raw reports out of Git. Contributions are
[MIT licensed](LICENSE); preserve third-party notices.
