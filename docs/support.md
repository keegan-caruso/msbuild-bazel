# Support and limits

## Qualified SDKs

| SDK / Framework | Qualified scope | Notes / limits |
| --- | --- | --- |
| `.NET` / `Web` / `Razor` / `Worker` | Build, Publish, app/test layouts, compiled Razor, static assets | `//tests/integration:{quickstart,sdk_web,worker_sdk,catalog_web}` |
| `Traversal` / `NoTargets` / `IL` / `Arcade` | Locked package SDKs, Build/Pack/Publish, deterministic IL | `//tests/integration:{traversal,notargets,il_sdk,arcade_sdk}` |
| **SDK & runtime locks** | `sdk_locks`, `runtime_locks` on Ubuntu 26.04 ARM64 + `//tests/integration:sdk_repository` checks | Verified release metadata and `MODULE.bazel.lock` |

## Limits

- Unknown SDKs/workloads, signing, ReadyToRun parity, and whole-repo upstream runtime/native parity are unqualified.
- Custom task/analyzer/generator reads, package side effects, and output ownership require explicit contracts; Build compiler selections do not qualify Pack/Publish.
- Build only trusted projects. Sandboxing and graph isolation provide different guarantees. Tree exports reject project-authored symlinks; Bazel may symlink exact split file exports.
- HTTP cache publication lacks atomic divergent-writer guarantees. Executable-test sharding is unsupported.
