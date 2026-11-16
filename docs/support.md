# Support and limits

The graph workflow with MSBuild is the sole backend.
Current baseline: SDK **10.0.400**, Bazel **9.3.2** only. Bazel 8.x is no longer supported.
`USE_BAZEL_VERSION` overrides the repository `.bazelversion`. Historical
qualification and timing pins below describe their original runs, not 9.3.2
qualification. The release gates in [the work queue](../WORK_QUEUE.md) track current
remaining SDK and platform requalification; each result below retains its recorded scope.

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

- Unknown SDKs/workloads and whole-repository runtime/native build parity are unqualified.
- Custom task/analyzer/generator reads, package side effects and output ownership
  require contracts. Build compiler selections do not qualify Pack/Publish changes.
- Sandboxing and graph isolation are distinct. Build trusted projects; exports reject
  links. HTTP publication has no atomic guarantee for divergent writers. Test sharding
  is unsupported.
