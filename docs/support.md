# Support and limits

Graph execution is the sole backend. Current baseline: SDK **11.0.100**, Bazel **9.3.3** only (Bazel 8.x dropped).

## Qualified SDKs

| SDK / project | Qualified behavior | Native suite (`//tests/integration:`) |
| --- | --- | --- |
| .NET | Managed graphs, Build/Publish, app/test layouts | `quickstart` |
| Traversal 4.1.82 | Nested coordinators, conditional/wildcard references, multi-target children, Pack/Publish | `traversal` |
| NoTargets 3.7.0 | `.proj`/`.csproj` file producers, nested Traversal, explicit products and downstream invalidation | `notargets` |
| Worker + Hosting 10.0.11 | Worker template, Build/Publish and bounded execution | `worker_sdk` |
| IL 10.0.0-rtm.25509.106 | `.ilproj`, managed consumers, deterministic DLL/PDB, Build/Publish | `il_sdk` |
| Arcade 10.0.0-beta.25509.106 | SDK composition, versioning, Build/Pack/Publish and generated packages | `arcade_sdk` |

## Limits

- Unknown SDKs/workloads and whole-repo runtime/native parity are unqualified.
- Custom task/analyzer/generator reads, package side effects, and output ownership require contracts; Build compiler selections do not qualify Pack/Publish.
- Build trusted projects. Sandboxing and graph isolation provide different guarantees. Tree exports reject project-authored links. Bazel may create symlinks for exact split file exports.
- HTTP publication lacks atomic divergent-writer guarantees. Executable-test sharding remains unsupported.
