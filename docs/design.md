# Design

MSBuild builds each selected graph in a fresh Bazel action. MSBuild retains SDK targets, configuration and scheduling within a graph. Shared evaluation avoids a process per project.

A graph builds in one Bazel action by default. With [explicit partitions](api.md#explicit-partitions), each group owns a disjoint set of synchronized projects. The macro derives local entry projects and producer labels from synchronized references. Bazel checks the resulting dependency edges for cycles. Each group uses the same runner and publishes its own configured products. The original graph target forwards those files to consumers, with a separate on-demand action to compose the complete workspace.

For a partitioned graph or an explicit project selection, each project has
a private Bazel target that depends on its direct references. It passes the
reachable projects and their direct edges through a transitive `depset`.
Each consumer flattens the set once to write the selection manifest and
choose compiler inputs. Shared dependencies appear once. Unrelated projects
stay out of the selection even when they share a producer partition.
These targets register no actions. Whole graphs skip them.

## Ownership

| Component | Owns |
| --- | --- |
| Bazel | Declared inputs/toolchains, producer actions, action caching, tests |
| ProjectSync | Evaluating projects into committed declarations and contracts |
| MSBuild | SDK targets, graph scheduling, compilation within each action |
| ArtifactTools | Package extraction, layout composition, MTP/VSTest protocols |

SDKs, runtimes, packages, and task tools are artifacts. NuGet resolves only in the explicit update job; committed locks and archive manifests become Bazel inputs for offline Restore. Downloaded and source-built SDKs share a layout contract; compilation and execution toolchains are separate. Downloaded SDK pins (`global.json` or `dotnet.sdk(version = ...)`) resolve release metadata once per SDK/platform, writing immutable archive facts to `MODULE.bazel.lock` (hashes verified on download; download availability does not imply MSBuild compatibility). Separate runtime declarations use the same metadata/lockfile flow; app `runtimeconfig` controls framework compatibility and roll-forward.

## Execution and caching

Sync records project paths, global properties, inputs, and output ownership. Builds consume that contract and restore from declared packages; definition, package, configuration, or explicit source-list changes require sync. Reviewed Compile globs expand Bazel-declared members per request (membership changes invalidate the graph action without changing prepared Restore). Custom task reads need reviewed declarations (evaluation does not trace arbitrary file access).

With complete `msbuild_sync(srcs = ...)`, evaluation, offline Restore and private compiler qualification run in a cacheable Bazel action; a local publisher writes/checks declarations. Without `srcs`, sync evaluates locally each run. Private qualification captures compiler/copy selections, keeps inputs isolated and verifies declared inputs before and after Build. Bazel caches the preparation and graph actions from their declared inputs. No separate per-project store or snapshot handoff is used.

A cache miss executes the whole declared graph action. Partition a large graph to let Bazel reuse unchanged groups after an edit.

Bazel can reuse a separate prepared Restore action across source edits. Linux stable-path actions bind available prepared packages read-only and verify their identity before use. Each graph execution evaluates fresh project instances.

## Invalidation

Keys include inputs, configuration, SDK/runner identity, outputs, and dependency roles. Dependencies are conservative unless a reference boundary is qualified. For separate partitions `A → B → C`, a changed C compiler DLL rebuilds B; A reuses compilation if B's compiler DLL is unchanged and A does not directly read C. MSBuild may select an authored reference assembly, SDK reference assembly, or implementation DLL; selected bytes govern compiler invalidation, while task/analyzer/tool reads keep conservative dependency keys.

Opt-in sync qualification runs a private Build to capture compiler and copy selections; fresh graph actions verify those selections against MSBuild's resolved inputs. App/test layouts include implementation dependencies. Hidden task reads and Pack/Publish selection changes require separate contracts.

See [API](api.md) for configuration and [support](support.md) for qualification/isolation limits.
