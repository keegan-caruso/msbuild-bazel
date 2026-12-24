# Performance versus raw MSBuild

## Component SDK build

Use the [source SDK example](../examples/source-sdk-app/README.md) with [component caching](api.md#cache-sdk-components-separately). On Ubuntu 26.04 ARM64 on a MacBook Pro (4 CPUs, 12 GiB), Bazel 9.3.3 built SDK 11.0.100 from VMR `297acf93` with `--jobs=2` and a local disk cache. Request `@dotnet//:layout --output_groups=components` for intermediate products, or `@dotnet//:layout --output_groups=+profile` for the full layout and all stage reports. Use a separate `--execution_log_json_file` for each command.

| Action | Seconds | Repositories built |
| --- | ---: | --- |
| `SourceSdkComponentRuntime` | 1,347.911 | Source build assets, Arcade, Cecil, command-line-api and runtime |
| `SourceSdkComponentCompiler` | 591.426 | 14 repositories including Roslyn, MSBuild, NuGet, ASP.NET Core and F# |
| `SourceSdkAssemble` | 330.034 | SDK only |

The three local actions took **37m 49s** in total. The first invocation built the runtime tree in 1,393.728 s including preparation. The next reused it and built the other two stages in 932.509 s. Downloads were already available. These single measurements include repeated source extraction inside the isolated actions. The full build below ran on different hardware, so these timings do not establish a speedup.

The repository reports show 1,105.57 s inside runtime, 192.01 s inside F# and 220.56 s inside SDK. Each repository ran once. The stage boundary preserves the VMR's package manifests, NuGet mappings and tool extraction. Changes to common source or bootstrap inputs can still invalidate every stage.

With the SDK built, the first `run //:app` took 7.519 s. A repeat took 0.165 s with no spawns. The same library edit as the full build below took 2.930 s and ran only `MSBuildGraph` and `MSBuildGraphRuntime`. Forced tests took 0.342 s before and 0.256 s after the edit. Sync took 2.735 s and the optional archive took 35.902 s.

### Independent F# compilation and HTTP recovery

On a Mac mini running an Ubuntu 26.04 ARM64 guest (4 CPUs, 12 GiB), the [source SDK app](../examples/source-sdk-app/README.md) used SDK 11.0.100, VMR `297acf93` and Bazel 9.3.3 with `--jobs=2`. The [private HTTP cache](support.md#component-cache-checks) had an 18 GiB limit. Disk action caching was disabled. A first producer with `components = True` seeded the runtime, then was interrupted after the compiler started. A second output base with [`split_fsharp = True`](api.md#cache-sdk-components-separately) reused the runtime over HTTP and ran F# alongside the other 13 compiler repositories. Both branches fed SDK assembly. The single action measurements below include source extraction and preparation. The branches overlap, so adding all four times would double count work.

| Producer action | Seconds | Declared outputs |
| --- | ---: | ---: |
| Runtime | 1,129.113 | 341 |
| Compiler dependencies without F# | 465.700 | 156 |
| F# | 396.080 | 3 |
| SDK assembly | 264.656 | 6,624 |

The second `bazel run //:app` took 760.497 s with a cached runtime and printed the expected greeting. The private cache retained 8,101,724,262 bytes. The compressed bootstrap package archive inside `bootstrap.tar` measured 813,459,876 bytes. The archive writer now closes its temporary copy before source expansion. Peak disk usage was not measured. Each branch extracted its own source and bootstrap trees. Hardware and cache state differ from the three-stage measurement, so the figures cannot establish a speedup.

After the producer stopped, the service switched to read-only mode. With a fresh output base in the same guest, run `bazel fetch //:app` then the [recovery command](../examples/source-sdk-app/README.md#reuse-a-trusted-remote-cache) with `--remote_download_outputs=all`. Bazel reported **43.987 s** excluding fetch, 13 remote hits and one local native toolchain package action. The app printed the same greeting. The server counted 12,177 successful GETs, no misses and no writes. Bazel shutdown timed out on defunct JVM PIDs. The producer JVM was confirmed defunct before consumer startup.

Run `tests/source_sdk/verify-recovery.jq` with `--arg components required` and the local runtime, compiler, F# and assembly entries from the two producer logs. The consumer matched all four action digests, 500 intermediate outputs including stage reports and 6,623 SDK layout files (1,390,265,628 bytes). This covers HTTP recovery within one guest, with shared repository downloads. Cross-machine HTTP transfer and eviction were not tested.

### Cross-host component recovery

We copied the three stages’ action entries and content blobs from the MacBook disk cache to a Mac mini Ubuntu 26.04 ARM64 guest. The mini prepared bootstrap inputs and native tools locally first. It requested the runtime, then both components, then the layout. Each request recovered one additional action from disk. Bazel reported 1.359 s, 0.786 s and 2.477 s respectively, excluding transfer and preflight.

The execution logs matched the producer’s action digests and every output path, size and digest for all three actions (341, 158 and 6,624 outputs including reports). For a copied disk cache, use `--arg cache disk` with the [SDK verification command](../examples/source-sdk-app/README.md#reuse-a-trusted-remote-cache). It compares the 6,623 product files including the mode manifest. This exercise covers disk cache reuse between two hosts with matching execution platforms. HTTP cache service performance and remote execution remain separate questions.

After the mini built the standalone packs and published both [component example](../examples/runtime-packs/component/README.md) apps, we repeated `bazel test @runtime_packs_app//:verify --jobs=1 --nocache_test_results --test_output=all` with a fresh output base and the same disk cache. It passed in **32.350 s** with 32 disk hits, including all three SDK stages, three native runtime actions, three packs and five MSBuild graphs. Two native toolchain package assemblies and two test actions ran locally. Only the SDK stages came from the other machine.

## Direct source SDK build

The [source SDK app](../examples/source-sdk-app/README.md) built .NET SDK 11.0.100 and runtime 11.0.0 from VMR `297acf93` on a Mac mini running Ubuntu 26.04 ARM64 (4 CPUs, 11 GiB). Use Bazel 9.3.3, `--jobs=2` and a separate `--execution_log_json_file` per command. Keep the same output base and disable disk and remote action caches. These are single Bazel elapsed times. The first build compiled the SDK from source and may have reused downloads.

| Step | Seconds | Execution log |
| --- | ---: | --- |
| `build @dotnet//:layout` | 1,796.208 | One `SourceSdkBuild` took 1,630.864 s, including 1,575.78 s in the upstream build |
| `run //:app` with the SDK built | 11.653 | Stage runtime, bootstrap graph runner, build graph and stage app |
| Repeat `run //:app` | 0.366 | Zero spawns |
| `test //:tests --nocache_test_results` | 0.287 | Forced test passed |
| Edit the library body and repeat `run //:app` | 2.469 | Only `MSBuildGraph` and `MSBuildGraphRuntime` |
| Repeat the forced test | 0.242 | Passed |
| Restore the library, then `run //:sync -- --check` | 3.137 | Passed after isolating the sync bootstrap home |
| `build @dotnet//:archive` | 30.475 | Only `SourceSdkArchive` |

The edit changed the greeting in `Library/Message.cs` from a literal to `string.Concat` with the same result. No app command built or extracted an SDK distribution archive. [Product comparison](support.md#net-11-vmr-on-ubuntu-arm64) covers the optional export. The largest observed filesystem usage was 28.63 GiB across the guest. Sampling began four minutes into the run at 15-second intervals, so short peaks could be higher.

### Independent SDK recovery

A separate [seed and recovery](../examples/source-sdk-app/README.md#reuse-a-trusted-remote-cache) ran in the same ARM64 guest. The two batch processes had separate input-only checkouts and output bases. They shared a repository cache and a 16 GiB loopback HTTP action cache. The producer exited before the read-only consumer started. Both printed the expected greeting.

| `run //:app` | Wall seconds | Bazel seconds | `SourceSdkBuild` seconds |
| --- | ---: | ---: | ---: |
| Local build with synchronous uploads | 1,734.390 | 1,733.085 | 1,675.307 |
| Fresh checkout with required cache hits | 15.431 | 13.911 | 0.131 |

The consumer recorded ten remote hits and one local native toolchain package extraction. The service stored 7,006,330,973 bytes and served 375 successful reads with no consumer writes. With top-level downloads the [verification script](../tests/source_sdk/verify-recovery.jq) matched action metadata for all 6,623 SDK outputs including the modes manifest (1,390,265,939 bytes). The timing covers a same-host app run with only the requested outputs materialized.

## Standalone runtime pack recovery

On a MacBook running Ubuntu 26.04 ARM64 (4 CPUs, 12 GiB), the [runtime pack example](../examples/runtime-packs/README.md) used Bazel 9.3.3, `--jobs=1` and SDK 11.0.100. These are single runs with a 6 GiB loopback HTTP cache and no disk action cache. Each command recorded its own JSON execution log.

| Step | Seconds | Result |
| --- | ---: | --- |
| Seed `test //:verify --nocache_test_results` | 1,461.701 | Fresh output base, no action hits, synchronous cache writes |
| Recover `build //:verify //:framework //:self_contained` | 45.517 | 24 remote hits, one local Debian package extraction |
| Force `test //:verify --nocache_test_results` | 2.318 | Both published apps passed |
| Repeat the build | 0.454 | Zero spawns |
| Add a print to `Program.cs` and force the test | 5.178 | Both app graphs, two layouts and test execution only |

The seed stored 3,222,001,077 bytes. We stopped the producer and verified that its PID was defunct. The consumer used a new checkout and output base on the same guest, with the service in read-only mode, `--remote_upload_local_results=false`, `--remote_download_outputs=all` and `--experimental_remote_require_cached` for the recovery build. All three native actions, the managed runtime graph and the three packs came from that cache. Repository downloads could be reused. Cross-machine recovery remains open. Guest filesystem usage sampled every 10 seconds reached 21.84 GiB including the cache, earlier build outputs and concurrent fixture work.

## Source SDK cache recovery

The earlier [archive-based source SDK app](https://github.com/keegan-caruso/msbuild-bazel/blob/8c934aea/examples/source-sdk-app/README.md#reuse-a-trusted-remote-cache) ran on a Mac mini with the MacBook Pro producer guest stopped. Both machines used native Ubuntu 26.04.1 ARM64 guests with 4 CPUs, 8 GiB, Bazel 9.3.3, SDK 11.0.100 and [rules at 770e5087](https://github.com/keegan-caruso/msbuild-bazel/tree/770e5087). Each row is one wall-clock observation.

| Operation | Seconds |
| --- | ---: |
| Producer run including synchronous cache uploads | 2,659.12 |
| Local SourceSdkBuild action within that run | 1,736.86 |
| Consumer fetch only | 77.28 |
| Consumer run after fetch | 11.20 |
| Consumer run with fresh checkout, output base and repository cache | 80.65 |

The producer command waited for an overlapping 103.35 s fetch. Do not add that fetch to the seed time. The HTTPS cache ran on the Mac mini with a 50 GiB limit. Reproduce with the example commands, two jobs, eight remote connections, no rc files and no disk action cache. For the last row skip the fetch and use fresh Bazel `--output_user_root` and `--output_base` directories. The guest image and Bazel executable were already present.

Both read-only consumers printed the expected greeting. Each recorded 11 remote hits and one local package extraction using the guest's `dpkg-deb`. The SDK action reported the producer's 411,486,942-byte archive with SHA-256 `dfdfe275375923ffd8a3bd91694ec46ff4f3614a937603b542b1b251defb358b`. Top-level downloads let Bazel run the app without transferring the full compiler. A separate run on the prefetched base with `--remote_download_regex='.*archive.generated/sdk[.]tar[.]gz$'` took 2.95 s. The recovered archive matched the producer file by `sha256sum`. These checks cover reuse of one cached build on this pair of hosts. They do not establish byte reproducibility across independent compilations.

## Bazel-only recovery after project-cache retirement

On macOS ARM64, the fresh consumer at `389ad528` recovered all 10 or 12 graph actions and the single Restore action over HTTP in every plan. At `a7c8635`, direct graphs used `no-remote`, so the consumer repeated all 73 compilations. The new `no-remote-exec` permits cache reads and writes while keeping execution local. Staged graphs already recovered at baseline.

Each cell gives **baseline / retirement**. Wall seconds include batch startup and synchronous cache traffic. One run per case on the same Mac mini (macOS 27.2.1, 10 CPUs, 16 GiB, four Bazel jobs, CPU limit four) shows the recovery difference. Edit times varied in both directions.

| Plan | Seed | Recovery | No-op | Body | API | Graph hits on recovery |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 10 direct | 26.78 / 26.20 | 19.74 / 5.27 | 2.46 / 2.29 | 7.12 / 7.48 | 8.20 / 7.17 | 0 / 10 |
| 10 staged | 29.36 / 28.05 | 5.31 / 5.38 | 2.38 / 2.28 | 8.47 / 7.89 | 9.41 / 7.51 | 10 / 10 |
| 12 split | 26.56 / 25.97 | 19.65 / 5.28 | 2.46 / 2.30 | 4.13 / 4.59 | 5.96 / 5.13 | 0 / 12 |

The seed ran 73 compiler tasks. Allocation is the sum of managed bytes allocated across seed graph runners. Peak RSS is the maximum resident size reported by macOS `/usr/bin/time -l` for the Bazel invocation. It excludes aggregate process-tree memory. Split-plan peak RSS increased, even as the GraphBuild DLL shrank from 376,832 to 266,752 bytes (runner directory 14,033,644 to 13,902,392 bytes).

| Plan | Seed allocation (MB) | Seed peak RSS (MiB) | Recovery compiles | Body compiles | API compiles |
| --- | ---: | ---: | ---: | ---: | ---: |
| 10 direct | 1,303.1 / 1,306.6 | 598 / 523 | 73 / 0 | 8 / 8 | 9 / 8 |
| 10 staged | 1,457.2 / 1,364.4 | 672 / 502 | 0 / 0 | 8 / 8 | 9 / 8 |
| 12 split | 1,348.4 / 1,352.7 | 567 / 691 | 73 / 0 | 1 / 1 | 3 / 2 |

All 8,700 paired path, SHA-256 and mode comparisons matched across 15 cases. Each workspace had 580 files totaling 20,190,865 bytes (20,190,949 after the API edit). Each producer exited before a fresh read-only consumer started. The new consumers recorded 17/17/19 AC and 5,506/5,506/5,516 CAS reads respectively. Neither revision repeated Restore after edits or executed graph actions on a no-op. This was same-host recovery with primed downloads and an empty loopback HTTP store per plan.

Prepare the [locked 73-project workspace](#locked-graph-partitions) in each checkout with `--infer-references`, SDK 11.0.100, Bazel 9.3.3 and an inventory containing only Iced 1.17.0 (archive SHA-256 `ebfe44e6fe66a921bbca2136cc750285965e0b8ecd4602f34050f8fbb6ea29a5`). Run sync and append targets as below. Use the [paired harness](../tests/graph_build/cache_recovery.py) from `2c46eb76` or later. The current run used the earlier harness from `fef02c65` before baseline report parsing and historical misses were handled.

```sh
python3 tests/graph_build/cache_recovery.py "$work" "$evidence"
python3 tests/graph_build/cache_recovery.py "$old_work" "$old_evidence" --baseline-rules "$old_rules"
```

### Inferred locked graph defaults

Run `python3 tests/graph_build/cache_recovery.py "$work" "$evidence" --defaults` on the inferred fixture above. The control supplies ten explicit staged partitions and cached Restore. The default omits both options. Sync chose ten groups and the macOS ARM64 executor read sources through the sandbox. This compares two partitioned Builds, each with one Restore on the seed.

The Mac mini used the batch, job and RSS settings above and a Bazel-produced SDK layout from the pinned macOS archive. The table shows one pair with [released helpers](api.md#native-aot-tools). Spawn counts include hits. Logical bytes count repeated inputs.

| Case | Wall s, staged / default | Bazel peak MiB, staged / default | Spawn records each | Logical GB, staged / default |
| --- | ---: | ---: | ---: | ---: |
| Seed | 25.155 / 24.791 | 500 / 512 | 16 | 8.804 / 8.771 |
| Fresh HTTP consumer | 5.174 / 5.185 | 634 / 649 | 16 | 8.804 / 8.771 |
| No-op | 2.257 / 2.262 | 341 / 367 | 0 | 0 / 0 |
| Body edit | 7.341 / 7.413 | 429 / 416 | 2 | 0.730 / 0.726 |
| API edit | 7.006 / 6.957 | 413 / 419 | 2 | 0.730 / 0.726 |

The managed comparison on `bc883e9d` with the same graph changes used 17 seed spawns and 9.661 GB in both lanes. The native toolchain removed the managed ArtifactTools bootstrap. Managed seed time was 27.705 / 25.567 s. Managed recovery peaks varied in direction across pairs (525 / 508 and 499 / 567 MiB). These samples show no consistent wall-time or memory advantage.

All 5,800 path, SHA-256 and mode comparisons across helper implementations matched (580 files per case, 20,190,865 bytes, 20,190,949 after the API edit). Both fresh consumers hit all ten graph actions and Restore. Both edits recompiled eight projects in one action without Restore. The app printed 80 before edits and 121 after. An added project target failed inference. These runs cover local execution and same-host HTTP recovery only.

### Stable Linux partitions

On Ubuntu 26.04.1 ARM64 at `fd70ced2`, all three fresh consumers recovered every graph action. All 580 files matched by path, digest and mode across plans for each case, and the app executed each time. The stable path runs Restore inside each executing graph. There is no separate Restore hit. The first two lanes repeat the same ten groups because stable paths use the same staging in both. The baseline lacks the locked partition metadata for this mode, so these are single-revision observations.

| Groups | Seed seconds | Recovery seconds | No-op seconds | Body seconds | API seconds | Body / API compiles |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 10 | 51.21 | 37.28 | 2.91 | 10.09 | 13.28 | 8 / 9 |
| 10 repeat | 49.03 | 37.43 | 3.11 | 9.90 | 14.68 | 8 / 9 |
| 12 split | 48.45 | 37.33 | 2.82 | 5.84 | 11.85 | 1 / 3 |

Seeds ran 73 compilers and allocated 1,132 / 1,132 / 1,176 MB across graph runners. Recovery and no-op ran zero compilers. Recovery read 16 / 16 / 18 AC and 6,298 / 6,298 / 6,308 CAS entries. No peak RSS measurement was taken on Linux.

Use the same fixture with the Linux ARM64 SDK archive, sync with `--extra_execution_platforms=//:restricted` and run `python3 tests/graph_build/cache_recovery.py "$work" "$evidence" --stable`. The Apple Container guest had four CPUs and 6 GiB. Set `DOTNET_PROCESSOR_COUNT=2` and point `RULES_MSBUILD_BAZEL` to a wrapper appending `--jobs=2 --local_test_jobs=1` to the launcher arguments.

## Profiling a smaller graph

On macOS ARM64 with Bazel 9.3.3 and SDK 11.0.100, a 22-project C# fixture used the fan-out shape from `SmallGraphUsesExplicitMeasurementsWithinCleanBudget` in [Partitions.cs](../tests/managed/Partitions.cs). Each of four branches referenced four private leaves and one shared project. Compare whole `app_graph(name = "graph")` with [profiled](api.md#automatic-partitions) `partitions = "auto"` after Sync. Use setup cost 100, default compile and external costs, and 5,000 body edits with zero API edits for `Leaf1_0`. These synthetic weights favor frequent private edits.

After each seed, change a private method in that leaf three times and run `bazel build //:graph --jobs=2` with a separate JSON execution log each time. Whole-graph edits took 6.010, 6.069 and 6.753 s. Profiled edits took 1.445, 1.367 and 1.417 s. Each profiled log showed one MSBuild graph action for the isolated leaf. The unprofiled default for small graphs stays whole. The single sequential seed runs took 8.192 s whole and 11.515 s split with different bootstrap reuse, so the modeled 5% clean-time limit is no guarantee of measured build time. Validate the tradeoff on the target graph.

Run `bash scripts/bazel.sh test //tests/suites:managed_Partitions` to check plan selection, explicit partition limits and fallback when setup is expensive.

## Upstream onboarding and ASP.NET Core build

On macOS ARM64, [rules at 28a442b0](https://github.com/keegan-caruso/msbuild-bazel/tree/28a442b09d0ed3f55e47d38898eb466bf165b936), Bazel 9.3.3 and SDK 11.0.100, ProjectSync initialized the original [CustomBindingExample](https://github.com/dotnet/AspNetCore.Docs/tree/52ce13bd5ae5a41046a84034201c4db551a875ca/aspnetcore/fundamentals/minimal-apis/samples/10.0/CustomBindingExample). The pinned SDK had only the .NET 11 ASP.NET Core reference pack. For builds, copy the sample directory at its original relative path and the upstream root `.editorconfig` into two fresh workspaces. Change only `net10.0` to `net11.0` in both projects and use an empty package source list.

Run `dotnet build "$project" -c Release -m:2` in one copy. In the other, [register the pinned SDK](api.md#initialize-an-existing-project) and run `bazel run @rules_msbuild//:init --jobs=2 -- --project "$project"` once. Measure `bazel build //:app --jobs=2` with separate JSON execution logs. Use the sample's relative project path for `project`. Repeat without edits, then change the root greeting in `Program.cs` to `Hello after edit!` and build again.

| Wall time, seconds | First build | No change | Greeting edit |
|---|---:|---:|---:|
| .NET CLI | 1.255 | 0.736 | 0.781 |
| Bazel | 5.935 | 0.239 | 2.396 |

These are single sequential runs, CLI first, with local tool downloads available. Bazel's first build excludes initialization (9.218 s reported by Bazel before executing the initializer) and includes graph runner bootstrap. No spawns ran on the repeat. The edit ran only `MSBuildGraph` and `MSBuildGraphRuntime`. Bazel was faster on the unchanged build and slower on this small edit.

After the edit, launch the CLI DLL and Bazel app independently with `ASPNETCORE_URLS=http://127.0.0.1:0`. The five requests in `TestCustomBindingExample.http` against their loopback ports matched response bodies and status codes (four 200, one 400). The original DLL hashes differed and the embedded PDB paths differed. In a separate CLI rebuild with `--no-restore --no-incremental -p:UseSharedCompilation=false "-p:PathMap=$baselineRoot=/_/workspace"`, the edited DLL matched Bazel byte for byte, as did both settings files, dependencies, runtime configuration and static web asset endpoints. This covers the adapted sample only.

### Other upstream project probes

For each pinned checkout below, run the Release ProjectSync DLL with `"$root" "$sdkDirectory" --init --project "$project"`. These probes measure the first onboarding blocker at the same rules revision. They do not establish build or test compatibility. For the first four projects, the initial SDK check failed. To check the next step, replace only the root `global.json` in a disposable copy with the rules pin. Those four and Roslyn required a [package lock](api.md#nuget-updates). The runtime pin was left intact.

| Pinned project | Requested SDK | First package requiring a lock, where reached |
|---|---|---|
| [Dapper](https://github.com/DapperLib/Dapper/blob/050288cf5c186af282848fbe760322c25de9a9ae/Dapper/Dapper.csproj) | 10.0.102 | Microsoft.NETFramework.ReferenceAssemblies 1.0.3 |
| [FluentValidation](https://github.com/FluentValidation/FluentValidation/blob/5903fa65863ec66dabf10646b9c09b33130a03e8/src/FluentValidation/FluentValidation.csproj) | 10.0.0 | Zomp.SyncMethodGenerator 1.6.17 |
| [Serilog](https://github.com/serilog/serilog/blob/f951c20cbccf2154eb09920437bd95e8b37f75c0/src/Serilog/Serilog.csproj) | 11.0.101 | PolySharp 1.17.1 |
| [Humanizer](https://github.com/Humanizr/Humanizer/blob/2af006adb52d9697a00e5efee4a9a29a3b558a84/src/Humanizer/Humanizer.csproj) | 11.0.100-rc.1.26425.128 | Polyfill 11.0.1 |
| [Roslyn core](https://github.com/dotnet/roslyn/blob/73470d978c7389401c92365a7161ebe6efef58ba/src/Compilers/Core/Portable/Microsoft.CodeAnalysis.csproj) | 11.0.100 | Roslyn.Diagnostics.Analyzers 5.15.0-1.26613.2 |
| [System.Collections](https://github.com/dotnet/runtime/blob/7cb993bb4abd2ca26fcc02e0234a4716e7a49ece/src/libraries/System.Collections/src/System.Collections.csproj) | 12.0.100-alpha.1.26609.104 | SDK mismatch |

### Upstream libraries with NuGet initialization

With [rules at 8b8e6d1a](https://github.com/keegan-caruso/msbuild-bazel/tree/8b8e6d1a), repeat the first four probes on fresh copies of those pins without Git metadata. Keep the macOS ARM64 host, Bazel 9.3.3 and SDK 11.0.100. For these compatibility probes, use the rules `global.json`, target only `net11.0` in each selected library and move Serilog's `net10.0` feature condition to that framework. Leave C# sources unchanged. Register the downloaded SDK as in [initialization](api.md#initialize-an-existing-project). Replace the root NuGet configuration with a single HTTPS V3 source at `https://api.nuget.org/v3/index.json` after `<clear/>`.

Use the same ProjectSync invocation as above. After initialization run `bazel build //:app --jobs=2` twice with separate JSON execution logs and `bazel run //:sync --jobs=2 -- --check`. Both successful cases generated native locks, an archive inventory and a library layout. Both Sync checks passed.

| Adapted library | Locked archives | First build | No change |
|---|---:|---:|---:|
| FluentValidation | 3 | 10.663 s | 0.313 s |
| Serilog | 2 | 8.978 s | 0.287 s |

Times are single Bazel elapsed measurements after initialization. The first builds ran package validation, graph bootstrap, graph build and layout. Neither repeat recorded a spawn. For each library, copy the Bazel-fetched archives to a local feed and use an empty `NUGET_PACKAGES` directory. Run `dotnet restore "$project" --locked-mode --source "$feed" -p:Configuration=Release -p:NuGetAudit=false`, then `dotnet build "$project" -c Release --no-restore -m:2 -p:UseSharedCompilation=false "-p:PathMap=$root=/_/workspace%2C$NUGET_PACKAGES=/_/packages"`. The DLL SHA-256 and XML documentation matched the Bazel layout in both cases. This compares the adapted library builds only. It does not cover upstream test suites or their original framework matrices.

### Dapper with reviewed mappings

Dapper and Humanizer initially failed because Nerdbank.GitVersioning referenced `build/PrivateP2PCaching.proj` outside the workspace. Set `NBGV_CacheMode=None` during discovery, restore and build. Keep the pinned project files, C# sources, props and targets. Use the same SDK 11.0.100, single NuGet source and copies without Git metadata as above. Select Dapper’s upstream `net10.0` target through the mapping.

Copy [dapper.json](../tests/graph_build/upstream/dapper.json) to the workspace as `mappings.json` and follow the [Init example](api.md#initialize-an-existing-project). It transfers `EmbeddedFiles`, `Folder` and `SourceRoot` during evaluation and pins the reviewed `Directory.Build.targets` with `version.json` as an input.

Init locked 11 archives. On macOS ARM64 with Bazel 9.3.3, the first build took 10.561 s and the repeat took 0.309 s with zero spawns. Sync passed. Add `-p:NBGV_CacheMode=None -p:TargetFrameworks=net10.0` to both CLI commands above. The DLL and XML documentation matched byte for byte. Changing the version from 2.1 to 2.2 reran the graph and layout actions and changed the DLL. Restoring the file reproduced the original DLL. These single runs cover the selected library only.

### Humanizer with a reviewed target

Repeat the [Humanizer pin](https://github.com/Humanizr/Humanizer/tree/2af006adb52d9697a00e5efee4a9a29a3b558a84) probe with the same SDK and a single-source root `NuGet.Config`. Keep the upstream projects, props, targets and C# unchanged. Copy [humanizer.json](../tests/graph_build/upstream/humanizer.json) to the workspace root as `mappings.json`. It selects `TargetFrameworks=net11.0` for the entry project and sets `NBGV_CacheMode=None` to avoid the package's private caching project. The reviewed `Directory.Build.targets` sets assembly attributes. Its contract pins the document digest and target name and includes `version.json` for Nerdbank.GitVersioning.

Run `bazel run @rules_msbuild//:init -- --mappings mappings.json --project src/Humanizer/Humanizer.csproj`. This locked 112 archives across Humanizer, its source generator and three Roslyn analyzer variants. The first `bazel build //:app --jobs=2` after initialization took 36.484 s and the repeat took 0.376 s with no recorded spawns. `bazel run //:sync --jobs=2 -- --check` passed. Changing only `version.json` from `4.0.0-preview.{height}` to `4.0.1-preview.{height}` reran the graph and layout and changed the DLL's version string to `4.0.1-preview.0`.

For two independent CLI controls, use the offline commands above with `NUGET_PACKAGES="$root/.nuget"`, add `-p:NBGV_CacheMode=None -p:TargetFrameworks=net11.0` to restore and build, and replace the path map with `"-p:PathMap=$root=/_/workspace%2C$sdkRoot=/_/sdk"` where `sdkRoot` contains the dotnet host. Both matched the Bazel reference assembly, XML and deps file byte for byte. All three implementations pluralized “person” to “people”, rendered 42 as “forty-two” and “quarante-deux” and parsed “one hundred five” as 105.

The three implementation DLL hashes differed. Their embedded PDBs listed the same 336 documents, with ordering differences in 69 generated token maps and four profile catalogs. To reproduce a deterministic comparison in a disposable copy, run `git -C "$root" apply "$rules/tests/graph_build/upstream/humanizer-ordering.patch"` before both builds. This [optional patch](../tests/graph_build/upstream/humanizer-ordering.patch) sorts YAML mapping keys ordinally during JSON serialization in Humanizer's source generator. With that single change, the Bazel and locked CLI implementation DLLs matched byte for byte. The rules never apply the patch automatically. These checks cover the selected library and sample calls only.

### Managed desktop projects

[Source pins, mappings and commands](../tests/graph_build/upstream/desktop11.md#managed-probes-on-macos-arm64)
for individual .NET 11 library graphs on macOS ARM64 with Bazel 9.3.3,
SDK 11.0.100 and two jobs. Each row is one successful build following
initialization and troubleshooting, then one immediate repeat. Downloads
and prior work may be cached. Each repeat recorded zero spawns and Sync
`--check` passed. WPF used host Perl and skipped reference API validation.

| Graph root | Projects | Locked archives | Build | Repeat | Identical DLLs vs CLI |
| --- | ---: | ---: | ---: | ---: | ---: |
| System.Windows.Forms | 8 | 49 | 76.732 s | 0.243 s | 29/32 |
| WindowsBase | 6 | 24 | 16.079 s | 0.188 s | 14/14 |
| PresentationBuildTasks | 1 | 9 | 7.025 s | 0.204 s | 14/14 |

A separate run selected the upstream SDK 11.0.100-rc.1.26425.128 through
the public Init target. With the same mappings and the WindowsBase filename
workaround, Build and Sync passed for all three roots. Build took 81.533 s,
18.590 s and 10.235 s respectively. The DLL match counts were identical
against CLI builds with that SDK. These single runs used different cache
states and do not establish a performance difference between SDKs.

The independent locked CLI builds used the same adapted inputs outside
Git. All 52 satellite DLLs matched by SHA-256. Accessibility.dll from
ILAsm differed in 18 bytes including the PE timestamp. Rebuilding
System.Windows.Forms.Primitives and then System.Windows.Forms in the
CLI tree with the Bazel Accessibility.dll and project reference builds
disabled reproduced both Bazel DLLs exactly. That diagnostic shares an
input, so the table retains the independent comparison. These runs do
not measure Windows runtime builds, upstream tests or remote cache reuse.

### CoreWCF libraries and solution

Use a fresh archive of [CoreWCF at aef18198](https://github.com/CoreWCF/CoreWCF/tree/aef18198b56b608d6940ddb2b8c0050a6bfe0862) without Git metadata. Keep the original projects, sources and NuGet.config. [Register SDK 11.0.100](api.md#initialize-an-existing-project) and copy [corewcf.json](../tests/graph_build/upstream/corewcf.json) to the workspace root as `mappings.json`. The mapping selects `net11.0` for projects using `TestTargetFrameworks`, disables Nerdbank's private project cache, declares the two Roslyn DLLs packaged from the Primitives output directory and pins the resource generation and configuration targets.

```sh
bazel run @rules_msbuild//:init -- --solution CoreWCF.sln --mappings mappings.json
bazel build //:workspace --jobs=2
bazel run //:sync -- --check
bazel test //:corewcf_primitives_tests //:corewcf_http_tests --jobs=2 \
  --test_env=ASPNETCORE_TEST_CONTENTROOT_COREWCF_HTTP_TESTS=.
```

Single elapsed measurements on macOS ARM64 with Bazel 9.3.3 exclude initialization. Each repeat recorded zero spawns and each Sync check passed. The separate library probes used `--project` with the respective `src/CoreWCF.NAME/src/CoreWCF.NAME.csproj` and built `//:app`. They omitted unrelated mappings and test settings.

| Selection | Projects | Locked archives | First build | No change |
|---|---:|---:|---:|---:|
| Primitives, netstandard2.0 | 3 | 74 | 12.270 s | 0.223 s |
| HTTP, netstandard2.0 | 4 | 87 | 14.381 s | 0.306 s |
| CoreWCF.sln | 31 | 240 | 52.267 s | 0.283 s |

The HTTP layout's Primitives and HTTP DLLs matched a locked Release CLI build byte for byte. Use the [offline comparison](#upstream-libraries-with-nuget-initialization) with `-p:NBGV_CacheMode=None` on restore and build. The CLI solution build also succeeded with `-p:TestTargetFrameworks=net11.0`, with warnings including NuGet audit findings. The solution probe covers the selected frameworks and excludes packaging.

Both sandboxed test targets failed. Primitives had 144 passes, 2 skips and 2 failures. HTTP had 297 passes, 11 skips and 81 failures. Across both, 56 failures reported a missing default keychain and 27 lacked an HTTPS certificate. The content-root setting above resolved 40 additional HTTP failures. Outside Bazel, `dotnet test` passed 146 Primitives tests with two skips. The CLI HTTP run was stopped after three minutes without completion.

## Historical measurements

**Historical evidence:** the remaining measurements predate complete project-cache retirement. Run historical commands against the recorded revision (or the [pre-retirement baseline](https://github.com/keegan-caruso/msbuild-bazel/tree/a7c86358984de8c60915fca651fb8a525895a0f3)).

### Bazel ownership of staged Builds

On macOS ARM64, we compared `a7c8635` with the staged Build change on the [locked 73-project fixture](#locked-graph-partitions). The ten partitions allocated 1,527,047,144 → 1,424,403,912 managed bytes in total during the initial Build (6.7% less). This measures cumulative runner allocations, not peak resident memory. Snapshot time summed over parallel partitions fell from 1.248 seconds to zero. The runner DLL shrank from 376,832 to 367,104 bytes, or 574,960 to 559,652 bytes including symbols and JSON.

| Bazel elapsed | Baseline | Bazel-only | Graph actions on both |
| --- | ---: | ---: | ---: |
| Initial build | 26.221 s | 25.919 s | 10 |
| No-op | 2.270 s | 2.324 s | 0 |
| Leaf1 body | 7.747 s | 7.638 s | 1 |
| Leaf1 public API | 9.601 s | 9.961 s | 2 |

One matched pair with warm SDK setup shows mixed wall time. Both initial builds executed one Restore and one runner bootstrap. No edit reran Restore. All 580 workspace files matched by relative path and SHA-256 in each case. The final workspace totaled 20,190,949 bytes. The unpartitioned Build also matched the initial partitioned workspace and executed 73 compiler tasks without snapshots. The removed snapshots lived in scratch space.

Use the locked fixture commands below with Bazel 9.3.3, SDK 11.0.100, `//:parts`, `--jobs=4 --local_resources=cpu=4` and `--action_env=DOTNET_PROCESSOR_COUNT=2`. Alternate revisions with `--override_module=rules_msbuild=$rules` in one warmed output base. Repeat unchanged, change Leaf1 from 1 to 42, then add a public method. Count executed actions from JSON execution logs. Sum `runnerAllocatedBytes` and `snapshotSeconds` from the ten initial partition reports only. On this host Bazel reported success before a denied shutdown sysctl.

With a local HTTP fixture, the same body edit rebuilt one partition with zero project hits and eight misses. Its output matched the Bazel-only build. The standalone HTTP control recovered all three projects after clearing its local cache. Stable-path recovery on Linux still needs a comparison before removing HTTP transport.

### Platform worker retirement

On macOS ARM64 with Bazel 9.3.3 and SDK 11.0.100, we built the locked 73-project fixture below with `--output_groups=+workspace --jobs=4 --local_resources=cpu=4 --extra_execution_platforms=//:restricted`. Both staged and direct partition builds reproduced the pre-removal direct baseline byte for byte across 580 workspace paths (20,190,865 bytes).

The GraphBuild runner DLL fell from 445,440 to 376,832 bytes. With symbols and JSON files, the runner directory fell from 674,712 to 574,960 bytes. The separate Roslyn probe completed ten requests on four workers with identical workspace bytes.

All 81 analysis tests passed with test caching disabled. With a clean environment, `DOTNET_PROCESSOR_COUNT=1` and `RULES_MSBUILD_GRAPH_SINGLE_NODE=1`, ProjectSync passed 85 tests with eight platform skips. The `qualify.py` and `remote.py` controls passed source invalidation, replay, eviction and corruption checks under the same settings. Linux edit latency and cache recovery need new measurements. Bazel reported successful builds before the host denied process inspection at shutdown.

Earlier platform-worker measurements and commands refer to the implementation before removal (revision `e51c0e0`).

### Cached package Restore

#### Locked graph partitions

The 73-project fan-out with Iced 1.17.0 on Leaf1 used one offline Restore across ten groups. The shared Leaf0 and each branch have their own Bazel target. An implementation edit rebuilt only the owning branch. A public API edit also rebuilt the entry. Neither edit ran Restore. All 580 workspace paths and SHA-256 hashes matched the whole graph at seed and after both edits. A no-op requested the workspace and ran no actions. A second run with `partitions = "auto"` matched the same files and action counts, taking 8.652 s for the body edit and 10.209 s for the API edit.

| Single observation | Whole graph | Ten groups |
| --- | ---: | ---: |
| Leaf1 body edit | 41.856 s | 8.231 s |
| Leaf1 public API edit | 44.578 s | 10.361 s |
| Bazel process peak RSS, body edit | 396 MiB | 389 MiB |
| Bazel process peak RSS, API edit | 367 MiB | 392 MiB |

macOS ARM64, Bazel 9.3.3 in batch mode, two jobs, managed SDK layout produced from the pinned .NET 11.0.100 archive. The first whole build followed a failed build and runner fix. Its Bazel peak RSS was 412 MiB versus 489 MiB for the initial grouped build. These are separate runs with different cache states. RSS excludes child processes. Timings are Bazel elapsed seconds before the host denied a shutdown sysctl. Treat these measurements as directional.

Use a fresh directory, a local feed containing Iced and a matching checked inventory. The run reused the [ten-package inventory](#locked-nuget-inputs) with a populated Bazel repository cache. Use the same inventory on both sides. Run the following with the pinned SDK selected by `RULES_MSBUILD_DOTNET_ROOT`.

```sh
python3 tests/graph_build/locked_fixture.py "$work" --archive "$sdk" --feed "$feed" --inventory "$inventory"
cd "$work"
bazel --batch run //:sync --jobs=2 --extra_execution_platforms=//:restricted
cat targets.bazel >> BUILD.bazel
# Run each case for whole, parts and direct. Use a fresh log path per call.
bazel --batch build "//:$target" --jobs=2 --output_groups=+workspace \
  --extra_execution_platforms=//:restricted --execution_log_json_file="$log"
```

Build once, repeat unchanged, change the return value in `Leaf1/Code.cs` from 1 to 2, then add `public static int Api() => 1;` to Leaf1. Compare `bazel-bin/<target>.graph/workspace` after each step. The seven-project control uses `--width 2`.

##### Partition recovery with Bazel HTTP caching

The original [recovery comparison](../tests/graph_build/cache_recovery.py) at `2d42f39` used one empty loopback HTTP store per plan. Bazel cached all three plans. The second plan also enabled the MSBuild project cache on that store. Each producer exits before a read-only Bazel consumer builds in a fresh output base. The consumer then edits Leaf1's implementation and adds a public method, with uploads enabled again.

| Plan | Initial build | Fresh recovery | Body (compilations) | API (compilations) | Final store |
| --- | ---: | ---: | ---: | ---: | ---: |
| 10 groups | 37.29 s | 6.22 s | 12.23 s (8) | 12.72 s (9) | 317.32 MB |
| 10 groups plus project cache | 38.58 s | 5.76 s | 11.12 s (8) | 13.28 s (9) | 318.45 MB |
| 12 groups | 37.26 s | 5.29 s | 5.94 s (1) | 9.70 s (3) | 317.20 MB |

One macOS ARM64 run per plan, SDK 11.0.100, Bazel 9.3.3 in batch mode, four jobs, two logical processors per .NET process. Times include Bazel startup, synchronous uploads and shutdown. The local launcher accepted exit 37 only after a successful build and the known shutdown sysctl failure. Store sizes include SDK and action data. These local measurements do not establish cross-host or Linux reuse.

All three consumers recovered every graph action with zero compilations. The project cache had zero hits in 17 edit lookups. All 580 workspace files matched by relative path and SHA-256 across plans for each case. The application returned 80 before editing and 121 after either edit. Compared with ten groups using only Bazel, twelve groups reduced cumulative runner allocations from 158.5 to 39.9 MB on the body edit and 207.2 to 130.1 MB on the API edit. Initial allocations increased from 1,467.9 to 1,514.4 MB.

The split moves Leaf1 and Middle0 into separate actions, leaving the other six projects together. This baseline predates [private reference pruning](#pruning-private-transitive-references), so an API change also invalidated Entry. This experiment selects the edit site in advance. Use measured edit frequencies before changing default groups.

Generate the locked workspace above with `--infer-references`, run sync and append the generated targets. From the rules checkout, use a disposable workspace and a new evidence directory per run. The script restores the edited source and BUILD file on exit.

```sh
python3 tests/graph_build/cache_recovery.py "$work" "$evidence"
# In the qualified Ubuntu ARM64 environment with its matching SDK fixture
python3 tests/graph_build/cache_recovery.py "$linux_work" "$linux_evidence" --stable
```

Stable paths use in-action Restore because `cache_restore` excludes that mode. Compare plans within each environment.

##### Sync without compilation

On the locked fixture above, generate a second workspace with `--infer-references`. Use separate fresh output bases with warm repository downloads. Add `--action_env=RULES_MSBUILD_SYNC_PROFILE=1` to the Sync commands and compare both generated files. These are single observations on macOS ARM64 with the same restricted execution platform.

| Metric | Full qualification | Inferred references |
| --- | ---: | ---: |
| Bazel Sync including SDK layout and bootstrap | 43.884 s | 12.326 s |
| ProjectSync total | 35.814 s | 4.211 s |
| Private SDK target execution | 31.470 s | 0.059 s |
| Compiler tasks | 73 | 0 |
| Managed allocations in ProjectSync | 1,075 MB | 342 MB |
| Files in private output and intermediate directories | 1,759 | 366 |
| Private bytes including Restore | 34.0 MB | 7.2 MB |
| Bazel process peak RSS | 396 MiB | 420 MiB |

The two graph files matched byte for byte. The inferred run spent 2.798 s in offline Restore and 0.858 s evaluating the graph. A subsequent direct partitioned Build took 32.337 s and matched all 580 workspace files. The combined time was 44.663 s. Nested profile timings overlap. Allocation counters exclude subprocesses and differ from peak memory. The measurements exclude a host denial of the JVM shutdown sysctl after successful completion.

With inferred references, the Sync action uses a Bazel parameter file to track the 439 C# paths. Removing their bytes from its inputs reduced the execution log entry count from 6,640 to 6,201. Both Leaf1 edits ran zero Sync spawns, and the resulting Builds matched all 580 files at each step. Adding and removing `Leaf1/Fresh.cs` each ran one MSBuildSyncPrepare. The original graph was restored after removal.

##### Core SDK inputs

Add `--core-sdk` to the locked fixture with `--infer-references`. This selects a Bazel filegroup over the split layout's `core` output group for this console graph. The SDK producer still extracts the full managed layout. The toolchain omits the ASP.NET runtime and templates. Keep the ASP.NET targeting pack because offline Restore requested it even on this graph (NU1101).

On macOS ARM64 the direct Build with workspace composition went from 8.54 to 8.03 GB summed over all spawn inputs, counting repeated files each time. This is logical volume, not disk usage or actual transfer. Both graph files and all 580 workspace files matched. The unchanged Build ran zero spawns. The seven-project control matched 52 files and printed 8.

For the pinned macOS ARM64 release archive only, replace `--core-sdk` with `--lean-sdk` to also skip extraction of unused CLI tools, localized resources and reference XML documentation. This English-only console fixture keeps the dotnet-format files linked by Roslyn and SDK tasks. The layout action checks surviving symlinks before publication. Use the regular layout for SDK features outside this fixture.

The lean fixture also sets `reuse_sdk_assemblies = True` on the toolchain. ProjectSync and GraphBuild load the engine from the declared SDK. With lean extraction alone the two bootstrap actions wrote 23.69 MB and logical Build inputs totaled 4.48 GB. Reusing the assemblies reduced these to 1.05 MB and 4.35 GB.

Compare the original fixture command above against `--infer-references --lean-sdk`. Use `direct` as the first build target in each workspace and request the workspace output. Capture separate JSON execution logs for Sync and Build. Both runs used fresh output bases with warm downloads and the same pinned archive, platform, two jobs and profile flags.

| 73 projects | Full Sync, managed layout | Inferred Sync, lean layout |
| --- | ---: | ---: |
| Bazel Sync | 45.435 s | 10.847 s |
| Direct Build with workspace | 32.291 s | 31.203 s |
| Combined elapsed | 77.726 s | 42.050 s |
| Bazel peak RSS during Sync | 390 MiB | 343 MiB |
| Bazel peak RSS during Build | 483 MiB | 397 MiB |
| SDK output file entries | 5,914 | 2,244 |
| SDK logical output | 685.7 MB | 350.8 MB |
| ProjectSync and GraphBuild bootstrap output | 28.67 MB | 1.05 MB |
| Logical Build inputs | 8.54 GB | 4.35 GB |
| Logical outputs across Sync and Build | 755.4 MB | 392.9 MB |

Sum `digest.sizeBytes` for `inputs` or `actualOutputs` across the relevant spawns. Logical bytes count repeated paths and symlink destinations. The archive and all 580 workspace files (20.19 MB) stayed identical. Both generated graph files matched and unchanged builds ran zero spawns. These are single observations. RSS excludes child processes. The combined times sum Bazel elapsed times, excluding the separate Sync publisher and the denied JVM shutdown sysctl.

##### Compiler time and Bazel scheduling

Use the 73-project lean fixture above with `profile_build = True`. Set both
`--jobs=N` and `--local_resources=cpu=N` on the direct Build. Use a fresh
target per row (`--pairs 4` generates four) and keep the SDK and Sync warm.
Each Build ran bootstrap, Restore, ten partitions and workspace composition.

| Concurrent partitions | Build elapsed | Sum of compiler task durations | Bazel peak RSS | Largest graph spawn peak reported by Bazel |
| ---: | ---: | ---: | ---: | ---: |
| 2 | 31.314 s | 32.388 s | 400 MiB | 203 MiB |
| 4 | 23.676 s | 39.682 s | 393 MiB | 204 MiB |
| 6 | 24.340 s | 45.853 s | 396 MiB | 206 MiB |
| 8 | 21.940 s | 66.298 s | 365 MiB | 207 MiB |

Four slots saved most of the elapsed time with less contention than eight.
With only `--jobs` changed, the four-CPU Bazel JVM ran at most four graph actions.
All 580 workspace hashes matched in each row. These single macOS ARM64 runs
do not measure aggregate process-tree memory. The restricted executor cannot
bind a local socket for a shared compiler server.

At two slots, 73 owned projects were evaluated once each, with zero additional
build-node evaluations. Evaluation took 2.191 s and compiler tasks took 32.388 s
out of 40.026 cumulative runner seconds. The ten runners allocated 1.37 GB.
In each partition's `report.json`, `compilerSeconds` sums Csc, Vbc and Fsc
event durations including waits. Tasks can overlap and do not count process
launches. `runnerAllocatedBytes` measures managed allocations during the bound
runner call, including other threads in that process and excluding children.

The [archived Roslyn experiments](https://github.com/keegan-caruso/msbuild-bazel/blob/79b7f0f10b7e3a38f6b4a64e7c7b06732c2795ff/docs/performance.md#reusing-roslyn-within-one-partition) cover compiler reuse within a partition and across Bazel actions. The benchmark patches and drivers were retired. Cross-command worker reuse remained unverified.

##### Static graph Restore on locked graphs

Add `--static-restore` to the locked fixture generator with
`--infer-references --lean-sdk`. Use `--jobs=4 --local_resources=cpu=4` and
the restricted execution platform above. Widths 2, 8 and 16 give 7, 73 and
273 projects. Build `direct` with `--output_groups=+workspace`.
These are separate fresh output bases with warm downloads on macOS ARM64.

| Projects | NuGet evaluation | Sync | Build | Of which cached Restore action | Combined |
| ---: | --- | ---: | ---: | ---: | ---: |
| 73 | Ordinary | 11.043 s | 23.834 s | 4.308 s | 34.877 s |
| 73 | Static | 8.986 s | 21.612 s | 2.163 s | 30.598 s |
| 273 | Ordinary | 22.751 s | 71.150 s | 13.817 s | 93.901 s |
| 273 | Static | 14.604 s | 58.406 s | 5.650 s | 73.010 s |

The 73-project pair used `--action_env=NUGET_XMLDOC_MODE=skip` during Build.
On 273 projects only the static run skipped XML. Other local validation
overlapped part of the larger control. Treat the timings as directional.
The NuGet step within Sync alone fell from 10.642 s to 2.617 s on 273 projects.
On seven projects full and inferred Sync emitted identical graph files with
static evaluation enabled. Initial, body-edit and API-edit workspace hashes
matched all 52, 580 and 2,180 files respectively by graph size. Both edits
skipped Sync preparation and Restore and rebuilt one and two partitions
respectively. Repeating an unchanged build ran zero spawns.

##### Partition boundaries for a frequently edited leaf

Use the static 73-project fixture above, with two jobs and two local CPUs.
The fixture's `--edit-group` changes only the explicit partition map.
`branch` keeps Leaf1 with its original seven neighbors. `leaf` assigns
Leaf1 its own target. `pair` keeps Leaf1 with its only consumer, Middle0,
and gives its six siblings a separate target.

| Group | Clean Build | Leaf1 body | Leaf1 API | Compiler tasks, body / API |
| --- | ---: | ---: | ---: | ---: |
| Branch | 31.461 s | 7.254 s | 8.053 s | 8 / 9 |
| Leaf | 29.633 s | 3.608 s | 8.529 s | 1 / 9 |
| Pair | 29.329 s | 4.264 s | 5.166 s | 2 / 3 |

The isolated leaf minimizes work for private edits. An API edit crosses two
partition boundaries. Pairing it with its consumer keeps the other six
projects cached for both edits. Both smaller groups add a graph action to
clean builds. Choose according to edit history and check the extra SDK input
volume. The default planner is unchanged.

Each row used a distinct target after SDK production and Sync, with a fresh
runner bootstrap and Restore. All 580 workspace hashes matched at every step.
Unchanged builds ran no spawns. The branch control overlapped other validation,
so these single observations do not establish a clean-build speedup.

A fresh `--edit-group pair` run with four jobs and four local CPUs took
9.270 s in Sync and 21.335 s in Build. The body and API edits took 4.108 s
and 5.149 s. The extra partition increased logical Build inputs from
4.34 GB to 4.69 GB because it also consumes the SDK.

##### Direct action CPU budget

For the 73-project locked fixture use `--infer-references --lean-sdk
--static-restore --edit-group pair` and build `direct` with the workspace
output. Set `--jobs=N --local_resources=cpu=N` and pass
`--action_env=DOTNET_PROCESSOR_COUNT=1 --action_env=NUGET_XMLDOC_MODE=skip`.
The former limits the processor count visible to each direct .NET action.
It does not enforce CPU affinity. Use a separate fresh output base per row.

| Jobs | Sync | Build | Combined | Body edit | API edit |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 2 | 9.518 s | 29.222 s | 38.740 s | 4.091 s | 5.145 s |
| 4 | 9.205 s | 20.182 s | 29.387 s | 4.122 s | 5.133 s |

All workspace hashes matched at each step. No-op builds ran zero spawns.
Removing the processor setting reran the 11 graph actions and reused Restore.
The largest graph spawn peak reported by Bazel at four jobs was 185 MiB
with one processor visible versus 204 MiB with automatic detection. The
Bazel process itself peaked at 400 MiB during the four-job Build.

For the original ten groups a separate processor-count check took 20.342 s
versus 21.691 s with automatic detection at four jobs, and 29.519 s versus
29.479 s at two. These single macOS ARM64 measurements support tuning for
the workload. The default remains automatic detection.

##### Per-project Restore inputs

Add `--action_env=NUGET_XMLDOC_MODE=skip` to the lean fixture's direct
Build to skip package documentation extraction. The Iced XML file accounted
for 6,615,761 bytes. Restore outputs fell from 10.37 MB to 3.75 MB and the
two consuming partitions dropped 13.23 MB of logical inputs together.
All 580 workspace hashes matched for the initial build and both edits.
On the seven-project control, toggling the flag restored and removed the XML
while preserving all 52 workspace files.

Declaring separate Bazel trees for each project's `obj` and each resolved package reduced Restore inputs across the ten Build actions from 2,280 file entries to 245. The 73 project trees were consumed 73 times instead of 730. Only two actions needed Iced. Summing `digest.sizeBytes` for input paths containing `.restore/` in the initial MSBuildGraph execution logs gave 103,672,810 versus 18,867,421 bytes (81.8% less). This counts repeated logical inputs. The 228 distinct Restore files stayed the same.

The same three output checks matched all 580 files. The body and API edits took 8.171 s and 10.199 s. Initial Build took 40.642 s versus 38.769 s previously, with Bazel peak RSS of 439 versus 489 MiB. These individual observations show less input duplication without establishing an initial build speedup.

##### Sync from validated archives

With the same 73 projects, ten locked archives and fresh output bases, using the shared validation receipt replaced ten MSBuildNugetExtract actions with one MSBuildNugetValidate action. Their outputs fell from 406 files (53,735,686 bytes) to one 2,482-byte receipt. MSBuildSyncPrepare consumed 6,640 files instead of 7,025. These figures come from `actualOutputs` and `inputs` in the Sync execution log. They exclude repository storage and NuGet's private working directories.

Both generated graph files matched byte for byte. Initial Sync took 44.997 s versus 45.662 s, with Bazel peak RSS of 387 versus 390 MiB. Qualification still took 36.529 s. The following Build reused the validation receipt. Record `--execution_log_json_file` on both Sync and Build to check reuse.

##### Direct sandbox Build for locked groups

Before [batched contract selection](#partition-contracts-and-direct-inputs), direct Builds validated selections in process. These measurements used ten groups and skipped ten MSBuildGraphContract actions and one MSBuildSdkDigest. All six builds compiled exactly 73 projects and matched the whole graph's 580 files. Every direct group reported `bazelCacheOnly = true` and zero snapshot time.

| Initial Build after Sync, median of three | Staged groups | Direct groups |
| --- | ---: | ---: |
| Elapsed | 38.108 s | 33.143 s |
| Bazel peak RSS | 478 MiB | 494 MiB |
| Managed allocations during graph evaluation | 450.5 MB | 430.5 MB |
| Spawns | 24 | 13 |
| Logical input bytes across spawns | 10.58 GB | 8.54 GB |
| Declared outputs across spawns | 54.81 MB | 54.79 MB |

Pass `--pairs 3` to the fixture above. After Sync, build `parts`, `direct`, `direct2`, `parts2`, `parts3`, `direct3` individually with the workspace output group and a separate JSON log for each. Each label runs its own runner bootstrap and Restore. All use the same SDK layout and validated inventory. Staged runs took 40.220, 38.096, 38.108 s. Direct runs took 34.993, 32.968, 33.143 s. The first pair overlapped ProjectSync tests. RSS covers the Bazel process only and varied from 473 to 677 MiB staged and 485 to 501 MiB direct. These runs do not establish a peak memory improvement. Allocations sum `projectEvaluation.bytes` across ten group reports and measure cumulative managed allocation during evaluation. Input and output totals sum execution log digest sizes, counting shared files once per consuming action.

| Single observation | Staged groups | Direct groups |
| --- | ---: | ---: |
| Leaf1 body edit | 8.179 s | 7.380 s |
| Leaf1 public API edit | 10.169 s | 8.578 s |
| Bazel peak RSS, body edit | 400 MiB | 390 MiB |
| Bazel peak RSS, API edit | 404 MiB | 391 MiB |

Both modes matched all 580 files after each step, ran one Build action on the body edit and two on the API edit, and ran zero spawns on a no-op. These edit checks used one target per mode in a separate run.

#### SDK fingerprint reuse

With [cache_restore](api.md#cache-locked-package-restore) enabled, reusing the runner's full SDK fingerprint reduced median C# edit time by 798 ms (19.7%). Only `MSBuildGraph` ran on each edit. All four workspace outputs matched by SHA-256 between revisions in every pair.

| Median per edit | Inline hashing (e020832) | Cached fingerprint |
| --- | ---: | ---: |
| Bazel elapsed | 4.046 s | 3.248 s |
| Graph action | 1.741 s | 0.893 s |
| SDK hashing inside graph | 849 ms | Skipped |
| Bytes hashed by graph file checks | 670.7 MiB | 16.7 MiB |

A cold build added one `MSBuildSdkDigest` process (538 ms in one run) and a 64-byte text file per runner. The SDK remains a declared input to both Build and Restore. Only Build consumes the fingerprint. The separate action can overlap with Restore and tool preparation. The bytes above count logical reads reported by `fileHash`, excluding Bazel's own work.

Use the Iced fixture and [edit protocol](#separating-restore-from-compilation) below on macOS ARM64 with Bazel 9.3.3 and a Bazel-produced SDK 11.0.100. Set `cache_restore = True` and `profile_build = True` on both revisions. Warm separate output bases, alternate order for five matched body edits and inspect the execution log and graph report.

```sh
bazel --batch --output_base="$base" build //:app --jobs=2 --repository_disable_download \
  --execution_log_json_file="$base/edit-$i.json"
```

Changing the SDK producer to append a line to its declared `ThirdPartyNotices.txt` reran fingerprinting, Restore and Build. Reverting restored the original hash. A sibling graph using the same runner reused the fingerprint. A filegroup exposing only the runner payload fell back to inline hashing. With a populated disk cache and a fresh output base, an edited build recovered both the fingerprint and Restore, then compiled changed source. This verifies local reuse only. Bazel reported success before a host `sysctl` denial during JVM shutdown. Timings exclude shutdown.

#### Package files and copies

For Iced 1.17.0 on net11.0, keeping only the SDK-selected library folder and package metadata reduced logical Restore output by **69.1%**. The original archive stays in Bazel's repository cache. Build linked seven read-only files (8,499,954 bytes), regenerated the local metadata and copied no package payloads. The previous implementation copied every payload into each Build workspace.

| Measure | Full tree (71a9197) | Selected folders |
| --- | ---: | ---: |
| Restore tree, files | 16 | 12 |
| Restore tree, bytes | 27,591,785 | 8,525,684 |
| Apply time, median | 5.65 ms | 4.36 ms |
| Graph action, median | 1.858 s | 1.793 s |
| Bazel elapsed, median | 4.194 s | 4.073 s |

Repeat the edit protocol below on each revision with `cache_restore = True`, `profile_build = True`, separate workspaces and separate warmed output bases. Sum file sizes under `bazel-bin/app_restore.restore`. Compare all workspace outputs by SHA-256. All four files matched in each of five alternating pairs. An earlier five-pair run before the profiling correction saved 48 ms at the median. Treat timing differences as directional. SDK hashing alone took 934 ms versus 867 ms at the median, a change comparable to the graph time difference. The file hash profile now counts bytes read through links, so historical byte counters are incomparable.

A fresh output base retrieved Restore from the local disk cache and recompiled edited source. All 12 Restore files matched the seed. A separate run with writable inputs copied all seven payloads privately. The offline three-project fixture copied the selected Newtonsoft.Json 13.0.3 DLL to the test output as an independent file. Both a package importing build props and `GeneratePathProperty` retained the full private layout. The sizes above exclude repository archives, sync outputs, caches and final binaries.

With explicit reference boundaries, the project cache also checks package DLLs used as copy sources. On macOS ARM64, the offline cached section of `//tests/integration:nuget_hierarchy` passed with a three-project Newtonsoft.Json 13.0.3 graph, including source, package input, native lock and exposed-path edits. The output DLL was an independent file with the original bytes. A 73-project Iced consumer that previously rejected the linked DLL also built successfully. Only declared input leaves can use these links. Output paths and parent directories remain subject to the existing checks.

#### Separating Restore from compilation

With [cache_restore](api.md#cache-locked-package-restore) enabled, a C# body edit ran only `MSBuildGraph`. Across five alternating pairs the median build saved 523 ms (11.3%). Each edited DLL differed from the previous edit and matched its ordinary Build counterpart byte-for-byte.

| C# edit, median | Ordinary Build | Separate Restore |
| --- | ---: | ---: |
| Bazel elapsed | 4.647 s | 4.124 s |
| Graph action duration | 2.341 s | 1.756 s |
| Restore or apply time in graph report | 594 ms | 5.6 ms |

At 71a9197 the separate action stored 16 files (27,591,785 logical bytes) for one consumed package, including the expanded package and retained archive. A first Restore took 709 ms in the warmup. Larger packages can increase storage, transfer and private copy costs. These results cover incremental edits on one host.

Reproduce on macOS ARM64 with Bazel 9.3.3, a Bazel-produced SDK 11.0.100 layout and the [ten-package inventory](#locked-nuget-inputs). Use a net11.0 library with Iced 1.17.0, its native lock and a method returning `typeof(Iced.Intel.Decoder).Assembly.GetName().Version!.Major + i` with a different literal for each pair. After sync, declare ordinary and cached targets from the same wrapper. Warm both once, then alternate target order for five edits with disk and remote caches disabled and the repository cache populated.

```sh
bazel --batch build "//:$target" --jobs=2 --repository_disable_download \
  --execution_log_json_file="$target-$i.json"
```

Compare Bazel elapsed, `MSBuildGraph` execution log duration and `restoreSeconds` in each graph report. The unchanged build ran no actions. Declaring the same C# file in `package_inputs` made a content edit rerun Restore. A stale native lock failed. After sync, a lock-only change and adding Microsoft.Bcl.AsyncInterfaces 6.0.0 both ran `MSBuildGraphRestore`. A three-project offline quickstart also passed the edit and lock checks and ran the test program.

For a recovery check, seed `--disk_cache` in one fresh output base, edit the source, then build in another with the same cache. The Restore action reported a disk-cache hit, all 16 file hashes matched, and compilation produced the changed DLL. Cross-host reuse is unverified. The host denied `sysctl` at JVM shutdown after Bazel reported successful builds. Measurements exclude shutdown.

### Locked NuGet inputs

For a ten-package Bzlmod inventory, validating the archives together cut median Bazel elapsed time by 15% and eliminated the expanded package trees from the graph input build. This measures only preparation of the locked inputs. It excludes Restore and compilation and says nothing about peak memory or final binary size.

| Measurement | Per-package extraction (6c7ff79) | Batch validation |
| --- | ---: | ---: |
| Bazel elapsed, median | 2.464 s | 2.092 s |
| Sum of package action durations, median | 868 ms | 127 ms |
| .NET package processes | 10 | 1 |
| Inventory intermediate files | 416 | 2 |
| Inventory intermediate bytes | 53,742,181 | 6,166 |

The action sum includes overlapping work. File counts and logical bytes cover the inventory under `bazel-bin/external`, including requests and receipts. They exclude the original 8,006,049 archive bytes, the SDK and shared caches. All ten receipt records matched. A single package edit now invalidates the entire validation action.

On macOS ARM64 with Bazel 9.3.3 and SDK 11.0.100 supplied by the managed layout action, use a disposable `//:validate` rule returning `DefaultInfo(files = depset(transitive = [info.archives, info.validations]))` where `info` is the `MSBuildPackageLockInfo` of `@nuget//:packages`. The fixture used BenchmarkDotNet and BenchmarkDotNet.Annotations 0.14.0, CommandLineParser 2.9.1, Iced 1.17.0, Microsoft.ApplicationInsights 2.23.0, Microsoft.Bcl.AsyncInterfaces 1.1.0 and 6.0.0, Microsoft.CodeAnalysis.Analyzers 3.3.3, Microsoft.Diagnostics.NETCore.Client 0.2.251802 and Microsoft.Diagnostics.Runtime 2.2.332302.

Use separate warmed output bases and a populated distdir. Alternate revision order, discard one warmup pair and measure five pairs. Change `i` per pair to force just the package actions. Sum their execution log `metrics.totalTime` values.

```sh
bazel --batch --output_base="$base" build //:validate --jobs=2 --distdir="$dist" \
  --repository_disable_download "--modify_execution_info=MSBuildNuget.*=+trial$i" \
  --execution_log_json_file="$base/trial$i.json"
```

Separately, `bazel build //:app @iced_assets//:files --lockfile_mode=error --repository_disable_download` succeeded from a fresh output base with a populated repository cache and no distdir. The Iced consumer ran one validator and zero extractors, then no package actions on repeat. All 13 raw entries matched the ZIP. An incorrect archive SHA-512 and an unknown extraction version failed. The host denied `sysctl` during JVM shutdown after Bazel reported success. Timings exclude shutdown.

### Declared ProjectSync preparation

On macOS ARM64, running ProjectSync directly removed one .NET launch and 577 source clones per preparation. The two generated declarations stayed byte-identical (228,280 bytes total). The source-only target dropped its 30,925-byte staging manifest and used a Bazel parameter file instead. A cold build ran 10 actions, down from 11. The private writable Restore snapshot still needed 578 clones. These are copy-on-write operations, so the counts do not measure physical disk savings.

| Measurement | Before (e3741cf) | Direct |
| --- | ---: | ---: |
| Source staging or projection, median | 123 ms | 62 ms |
| Evaluation-only preparation action, median | 1.862 s | 1.733 s |
| Evaluation-only Bazel elapsed, median | 3.809 s | 3.743 s |
| Evaluation-only Bazel process peak RSS, median | 358 MiB | 337 MiB |
| Full cold build, single observation | 43.981 s | 47.046 s |
| Full unchanged build, single observation | 2.065 s | 2.166 s |
| Full leaf body edit, single observation | 40.634 s | 41.284 s |

Preparation improved in all five evaluation-only pairs. Full qualification showed no end-to-end speedup. On the cold run, Restore and private compilation together took 34.46 → 37.42 s. Both unchanged builds skipped preparation. RSS covers the Bazel process alone.

To repeat, use the width-8 publication fixture with 1,024 KiB per leaf, an executable Entry with apphost disabled, and SDK 11.0.100 supplied by the managed SDK layout action. Declare the 73 projects' C# sources, project files, binary resources and root global.json as sync sources (577 files). Select Entry, set referenceBoundary, disable transitive project references and source-control queries, and use single-node MSBuild. Run Bazel 9.3.3 in batch mode with separate output bases per revision.

```sh
bazel --batch build //:sync --jobs=2 --action_env=RULES_MSBUILD_SYNC_PROFILE=1 --profile=sync.profile.gz
```

Compare cold, unchanged and Leaf1 method-body edits with default qualification. Then set `package_build = False`, warm each revision once, and alternate order for five pairs of distinct Leaf1 edits. Use the profile's qualification action duration, the logged source phase and Bazel elapsed time. The host denied `sysctl` on JVM shutdown after Bazel reported successful builds. The measurements exclude shutdown.

### Graph product publication

The previous graph tree mixed products with staged sources, restore state and timing reports. On a forced rebuild with unchanged sources, 594 of 2,333 files changed. The split keeps 578 product files (204.22 MiB) in each DLL export's input tree, down from 2,333 files (342.17 MiB). Only the separately declared report changed. Both exports stayed cached. Any product change still invalidates both exports, even when neither selected DLL changes.

#### Fresh graph actions

Native macOS ARM64, Bazel 9.3.3 in batch mode, SDK 11.0.100, two Bazel jobs, one MSBuild node. Each version used a separate warmed workspace. We measured one pair per case against the tree merged in #277, alternating execution order across edits. Each graph action started with an empty project cache and built all 73 projects. Elapsed seconds include analysis and both requested exports. Graph seconds come from Bazel's execution log and include staging, Restore, compilation and publication.

| Edit | Elapsed before | Elapsed split | Graph before | Graph split | Changed product files | Exports run before → split |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Forced unchanged | 49.671 | 49.413 | 45.394 | 45.869 | 0 | 2 → 0 |
| Entry | 49.340 | 49.692 | 45.110 | 46.133 | 2 | 2 → 2 |
| Middle0 | 50.580 | 50.299 | 46.386 | 46.798 | 4 | 2 → 2 |
| Leaf0, shared by all eight middle projects | 50.084 | 50.020 | 45.999 | 46.554 | 20 | 2 → 2 |

The four calls totaled 199.675 → 199.424 s. Graph actions totaled 182.889 → 185.354 s, including 167.798 → 169.265 s reported by the runner before publication. Graph time increased in each pair.

All 578 product paths and SHA-256 hashes matched across versions at each step. The entry DLL changed only on the entry edit. The independent sibling export never changed. These are single observations, so small elapsed differences cannot establish a speedup or regression. The sandbox required the same preinitialized NuGet migration marker and single-node settings in both disposable rules copies. Bazel reported success before a macOS `sysctl` denial during JVM shutdown. Interrupted runs and bootstraps are excluded.

A one-project control (four inputs, 560 bytes, one DLL export) used six pairs per case. Median elapsed time was 5.733 → 5.521 s for forced unchanged builds and 5.515 → 5.608 s for edits. The export ran 6 → 0 times unchanged and 6 → 6 times edited.

#### Opt-in assembly publication

Pass `--split` to the generator below. The same 73-project macOS setup produced 219 individual assembly, reference and symbol outputs plus the remaining project trees. All 578 paths and SHA-256 hashes matched the unsplit Build after requesting the compatibility workspace. A quickstart body edit preserved the library reference hash, and adding a public method changed it. Compare within one source revision. In this environment the SDK embedded the enclosing checkout's Git revision in AssemblyInformationalVersion, changing DLLs and PDBs across commits. Keep tool bootstrap and optional workspace reconstruction separate from incremental measurements.

With scoped consumers, the execution log showed one graph input per DLL export (previously 578) and no workspace composition. The same two exports requested Entry and the unrelated Leaf63. Single observations on the same fixture follow. The graph still built all 73 projects on each invocation.

| Case | Bazel elapsed | Graph action | DLL exports executed |
| --- | ---: | ---: | --- |
| Seed | 49.528 s | 45.794 s | Entry and Leaf63 |
| Entry body | 49.217 s | 45.608 s | Entry |
| Middle0 body | 49.689 s | 46.170 s | Neither |
| Shared Leaf0 body | 53.821 s | 49.569 s | Neither |

In quickstart, a library body edit reran the implementation export and application layout. The reference export and application assembly export stayed cached. The composed application printed the new message.

#### Native file exports

On the [73-project SDK fixture](#sharing-the-sdk-and-removing-partition-startups),
we built the graph first, then requested 75 `msbuild_graph_output(path = ...)`
targets in one Bazel invocation. The targets selected every implementation
DLL, the Leaf0 reference DLL and the Entry PDB. These timings cover the
export step only. The standard app build needs no extra file exports.

| Export step | ArtifactTools at `9757b7b` | Bazel symlinks |
| --- | ---: | ---: |
| First request, including any exporter bootstrap | 6.493 s | 2.465 s |
| Median of three fresh sets of names after warm-up | 4.869 s | 2.069 s |
| Managed export actions per set | 75 | 0 |
| Regular file bytes copied per set | 67,807,040 | 0 |

Each pair used the same products by SHA-256. After warm-up the order
alternated between versions. Each set used new target names to force
publication. Bazel created 75 symlinks without an export manifest or a
managed process. Link metadata and the original graph products are excluded
from the byte count. Median maximum RSS from `wait4` was 370.4 versus
358.1 MiB, a per-process observation over three runs.

An Entry edit refreshed the DLL and PDB links and a downstream consumer.
The next no-op reran none of them. All 148 files in the runtime directory
matched the reference layout, and exporting `Entry/Code.cs` failed the
ownership check. The same macOS shutdown restriction described in the
fixture applied to these runs.

For a two-export check, pass `--split` to the [publication fixture](#reproduce-the-large-graph).
Build `//:graph` first, then run the following from the generated workspace
with `rules` pointing to this checkout. The profile should show two symlinks
and no `MSBuildGraphOutput` or `MSBuildGraphWorkspace` action.

```sh
"$rules/scripts/bazel-launcher.sh" --batch build //:entry //:sibling --jobs=2 --profile=exports.profile.gz
```

#### Copy-local files in split builds

On the same Mac, each runtime consumes the producer's original DLLs and PDBs plus a small index of identical copies. Sizes below sum file lengths, including indexes for the graph. They exclude diagnostics, scratch, the optional reconstructed tree and any savings from content-addressed storage. MSBuild still creates the original copies during Build.

| Projects | Fixture inputs | Complete layout | Published graph | Copies removed | Bytes saved |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 73 | 577 | 578 files, 204.22 MiB | 301 files, 66.17 MiB | 286 | 67.6% |
| 273 | 2,169 | 2,178 files, 802.70 MiB | 1,109 files, 264.12 MiB | 1,086 | 67.1% |

At 73 projects all logical paths and SHA-256 hashes matched the control at seed and after each edit. We also materialized and verified the workspace at seed and after the final edit (0.244 and 0.314 s for composition). Neither DLL export required that action. The three fresh Bazel edit calls totaled 152.727 s with copies and 159.252 s with indexes (+4.3%). These were separate single runs with other validation on the host. The indexed seed included tool bootstrap, so it is excluded. The export counts were unchanged.

The 273-project build took 203.464 s including tool bootstrap (193.859 s graph action). All 2,178 reconstructed files matched the declared products and indexed sources. Workspace composition took 0.825 s. This was a scale check with concurrent work, without an independent 273-project baseline. A 1,057-project fixture (width 32, 64 KiB per leaf, 8,425 inputs) passed Bazel analysis only.

**Cost of checking copies.** Six alternating pairs on the same 73-project products, after a warm-up pair, took a median 0.187 s with copies and 0.370 s with indexes. This times the standalone `GraphBuild.dll publish` process including startup and excludes preparing the identical staging trees.

**Retained builds.** We compared the same graph runner with separate warmed project caches and fresh staging directories, alternating order across three rounds. Each pair used the same edit and matched on all 578 logical output hashes. Times include Restore and publication and exclude Bazel, input staging and layout composition.

| 73-project case | Median with copies | Median with indexes | Change | Cache hits in both |
| --- | ---: | ---: | ---: | ---: |
| Unchanged | 5.940 s | 6.306 s | +6.2% | 73 |
| Entry body | 6.776 s | 6.938 s | +2.4% | 72 |
| Middle0 body | 6.706 s | 6.877 s | +2.6% | 72 |
| Shared Leaf0 body | 6.416 s | 6.707 s | +4.5% | 72 |

The 12 measured invocations totaled 76.403 → 80.681 s (+5.6%). Runner time before publication totaled 74.287 → 75.349 s. An earlier round overlapping the 273-project build totaled 27.450 → 31.048 s (+13.1%) and is excluded from the medians. Its leaf pair straddled the end of that build. These are local observations with three samples per case.

To reproduce, run the generator below with `--split` and use `--split --keep-copies` as the control. Add `--width 16` for 273 projects. Request `--output_groups=+workspace` separately to measure full composition. For retained builds use the command below with `--publish OUT 0 PLAN`, where PLAN is the corresponding absolute path to `bazel-bin/graph.publication.json`. To time only publication, copy the unmodified products and report into a fresh stage and run `dotnet GraphBuild.dll publish CONTRACT STAGE OUT Build 0 PLAN`.

#### External project dependencies

On macOS ARM64, three [graph targets](api.md#external-project-dependencies) built the [73-project fixture](#reproduce-the-large-graph) from one synchronized contract. The fixture had 438 C# files, 73 project files and 64 embedded 1 MiB resources. With `global.json` and the generated contract, the 577 input files totaled 67,306,742 bytes. Both builds used split assembly publication and produced the same entry layout.

| Body edit | One graph | Three graphs | Projects compiled in three graphs |
| --- | ---: | ---: | ---: |
| Entry | 50.401 s | 13.159 s | 1 |
| Middle0 | 51.641 s | 62.738 s | 72 |
| Shared Leaf0 | 51.218 s | 5.785 s | 1 |
| **Total** | **153.260 s** | **81.682 s** | **74** |

The shared leaf's reference assembly stayed stable. Only its own graph compiled and the layout picked up its new implementation. The middle edit rebuilt all 71 projects owned by the middle target. With `DisableTransitiveProjectReferences=true`, the entry graph also reads the eight middle implementations and their copy indexes for SDK dependency resolution, so it ran again. Grouping frequently edited projects with many other projects can be expensive.

These are single elapsed times from Bazel 9.3.3 in batch mode with two jobs, SDK 11.0.100 and one MSBuild node per action. We warmed both builds, alternated which ran first and compared all 147 layout files byte for byte after each edit. The timings include the layout and exclude initial tool bootstrap. The local harness used a verified cached SDK archive and initialized the NuGet migration marker in disposable action directories. Bazel reported successful builds before a sandbox restriction on `sysctl` during shutdown. These measurements cover fresh local actions only.

**Reproduction.** Run from the rules checkout after setting up the pinned tools.

```sh
source scripts/env.sh
rules="$PWD"
work=$(mktemp -d)
python3 tests/graph_build/publication_fixture.py "$work/graph" --rules "$rules" --width 8 --kib 1024
bash scripts/dotnet.sh build tools/ProjectSync -c Release
printf '%s\n' '{"projectDefaults":{"referenceBoundary":true,"properties":{"DisableTransitiveProjectReferences":"true"}}}' > "$work/graph/mappings.json"
bash scripts/dotnet.sh tools/ProjectSync/bin/Release/net11.0/ProjectSync.dll \
    "$work/graph" "$DOTNET_ROOT/sdk/11.0.100" Entry/Entry.csproj --mappings mappings.json
```

Replace the fixture's BUILD file with the following targets.

```starlark
load(":graph.generated.bzl", "app_graph")
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_layout")

app_graph(name = "whole", split_outputs = True)
app_graph(name = "shared", split_outputs = True, entry_projects = ["Leaf0/Leaf0.csproj"])
app_graph(
    name = "branches",
    split_outputs = True,
    entry_projects = ["Middle%d/Middle%d.csproj" % (i, i) for i in range(8)],
    external_projects = [":shared"],
)
app_graph(name = "top", split_outputs = True, entry_projects = ["Entry/Entry.csproj"], external_projects = [":branches"])
msbuild_graph_layout(name = "control", graph = ":whole", project = "Entry/Entry.csproj")
msbuild_graph_layout(name = "launch", graph = ":top", project = "Entry/Entry.csproj")
```

In the generated workspace use the [batch command](#reproduce-the-large-graph) with `--output_groups=+diagnostics` and separate profiles for `//:whole //:control` and `//:shared //:branches //:top //:launch`. Warm both, then repeat both after each cumulative edit and run `diff -rq bazel-bin/control.layout bazel-bin/launch.layout`. The separate four-project test, `python3 tests/graph_build/external_projects.py`, also verified executable output, public API invalidation, a shared dependency and fallback when reference assemblies are disabled.

#### Explicit partitions

On the [73-project graph](#external-project-dependencies), we compared the three manually wired targets with [ten explicit partitions](api.md#explicit-partitions). Both used the same synchronized contract and disabled transitive project references. The ten groups kept the entry and shared leaf separate and gave each middle project and its private leaves their own group.

| Case | Three graphs | Ten partitions | Projects compiled, three / ten |
| --- | ---: | ---: | ---: |
| Initial build | 69.116 s | 52.145 s | 73 / 73 |
| Entry body | 13.055 s | 12.834 s | 1 / 1 |
| Middle0 body | 61.914 s | 19.203 s | 72 / 9 |
| Shared Leaf0 body | 5.764 s | 5.915 s | 1 / 1 |
| **Three edits** | **80.733 s** | **37.952 s** | **74 / 11** |

All 147 layout files matched byte for byte after the initial build and each edit. The middle edit compiled one eight-project branch and the entry project. The shared leaf's reference assembly stayed stable, so only its partition compiled. Repeating the final build ran zero graph actions. The top and leaf differences are small relative to the uncertainty of a single run.

These are single, sequential Bazel elapsed times including layout, using the Mac settings and sandbox accommodations above. We alternated the order of the two builds across edits. Initial builds include tool bootstrap (three runners versus one shared runner), share cached SDK inputs and are excluded from the edit total.

At width 16 we ran 273 projects in 18 partitions (2,169 inputs, 1,638 C# files, 256 MiB of embedded resources). The initial build took 147.267 s. Entry, Middle0 and shared Leaf0 edits took 34.012 s, 46.329 s and 6.737 s, compiling 1, 17 and 1 projects respectively. Each layout's 546 DLLs and PDBs matched their producer files by SHA-256. Only the edited DLL and PDB changed per edit. This was a scale check without a separate baseline.

The [Restore and evaluation comparison](#restore-and-evaluation-across-partitions) uses this run as its baseline.

**Reproduction.** Add the following to the [external dependency fixture](#external-project-dependencies). Build `//:grouped //:result` and `//:shared //:branches //:top //:launch` separately with the same batch settings and diagnostics. Compare `bazel-bin/result.layout` with `bazel-bin/launch.layout` at each step. For the larger case, change the generator width and all three occurrences of `8` below to `16` and build only `//:grouped //:result`.

```starlark
app_graph(
    name = "grouped",
    partitions = {
        "entry": ["Entry/Entry.csproj"],
        "shared": ["Leaf0/Leaf0.csproj"],
    } | {
        "branch%d" % i: ["Middle%d/Middle%d.csproj" % (i, i)] + [
            "Leaf%d/Leaf%d.csproj" % (j, j) for j in range(i * 8, (i + 1) * 8) if j != 0
        ]
        for i in range(8)
    },
)
msbuild_graph_layout(name = "result", graph = ":grouped", project = "Entry/Entry.csproj")
```

Run `python3 tests/graph_build/partitions.py` after building ProjectSync to check a four-project diamond against a single graph. This compares executable output, runtime layouts and full workspaces, verifies that reordering is a no-op and tests project moves, body and API changes, invalid ownership and cycles.

#### Shared partition restore

Run `python3 tests/graph_build/partitions.py --shared` after building ProjectSync in Release. On macOS ARM64 with SDK 11.0.100 and Bazel 9.3.3, the three-group diamond used one restore on the first build. Source body and API edits reused it. The test compares the complete workspace and runnable layout to an unpartitioned build.

With synchronized reference metadata, the same diamond evaluated just one app project, two middle projects and one leaf in their respective build actions. The workspace and layout still matched after regrouping and a definition edit. Replaying the 73-project entry action against the saved products evaluated one node with 72 external bindings and preserved the entry DLL, PDB and runtime manifests.

A separate 73-project run used the archive-backed SDK fixture at `f817ac3`, automatic partitions, restricted IPC, two jobs, a managed SDK layout and `share_restore = True`. The one restore action took 3.79 s on the first build. The no-op and three source edits executed zero restore actions. All 148 runtime files matched the retained reference hashes in each case. Local checks used a pinned offline archive and verified successful Bazel completion and output contents before a host restriction on JVM shutdown (`sysctl`, exit 37). These runs do not qualify remote reuse or other platforms.

Run `python3 tests/graph_build/independent_restore.py` for two independent groups. The initial build executed two restores. After editing only Other's project definition and rerunning sync, one restore and one partition build executed. The complete workspace matched the whole build both times. The connected diamond still shared one restore, and its leaf action received only the leaf's restored assets. Both `--shared` and `--reference-inputs` passed with the cached SDK archive and restricted platform.

#### Intermediate implementation edits

Run `python3 tests/graph_build/partitions.py --reference-inputs` for the diamond control with transitive project references disabled. It checks the entry action's declared inputs, compares runtime and workspace bytes with a whole build, and exercises a middle body edit, a public API edit, and removal of a private dependency.

In the 73-project fixture above, changing the constant in `Middle0.Value()` from 1 to 2 after the leaf edits rebuilt its eight-project group. The entry stayed cached and the app result changed from 89 to 90. Only `Middle0.dll` and `Middle0.pdb` changed among 148 files. Adding a public constant rebuilt the group and entry (nine compiler tasks). The five standard cases matched every saved layout hash. In single clean runs, the entry action took 5.16 s with shared restore alone and 3.12 s with owned evaluation and reference inputs. Total Bazel elapsed time was 46.75 s and 46.36 s respectively. These are single observations from the restricted local host.

#### Restore and evaluation across partitions

We repeated the width-16 experiment above with [the original partitions implementation](https://github.com/keegan-caruso/msbuild-bazel/commit/c85654e842c5aeb5d9b69d66d9030ce7a6c6eb5a) as the baseline. The optimized runner uses static graph Restore for eligible closures and evaluates fresh external projects directly into MSBuild `ProjectInstance` objects. The entry still reads all 272 external definitions. On the entry edit, Restore fell from 12.37 to 6.82 s and evaluation from 6.53 to 5.26 s.

| 273 projects, 18 partitions | Baseline | Optimized | Projects compiled in each run |
| --- | ---: | ---: | ---: |
| Initial build | 147.267 s | 140.300 s | 273 |
| Entry body | 34.012 s | 27.229 s | 1 |
| Middle0 body | 46.329 s | 39.303 s | 17 |
| Shared Leaf0 body | 6.737 s | 7.240 s | 1 |
| **Three edits** | **87.078 s** | **73.772 s** | **19** |

The edit total fell 15.3%. All 547 layout paths and SHA-256 hashes matched across versions at every step. These are sequential Mac runs with the batch settings above, including layout. The first leaf timing overlapped local checks. Reversing and reapplying that edit in alternating order took 7.007 and 6.800 s on the baseline versus 6.708 and 6.774 s with the change. The isolated leaf uses ordinary Restore in both builds.

To reproduce, generate and sync a fresh width-16 fixture in each checkout. Build `//:grouped //:result --output_groups=+diagnostics` after each cumulative body edit and inspect `bazel-bin/grouped__entry.graph/report.json` for the runner timings. Run `python3 tests/graph_build/partitions.py` for a smaller 32-project comparison with a whole graph and assertions on both Restore paths.

**Threshold.** We also timed just `dotnet restore` in fresh workspaces with an empty local source, SDK 11.0.100, Release, audit off and transitive project references disabled. We toggled `-p:RestoreUseStaticGraphEvaluation=true` in alternating order, twice per mode. Static evaluation added about 0.12 s at one project, broke even near nine, saved 0.02–0.07 s at 17 and saved about a second at 73. Assets, dependency specs and generated NuGet props and targets matched after normalizing workspace paths. In the 32-project diamond test with transitive references enabled, static Restore took 1.19–1.22 s versus 1.24–1.59 s for ordinary Restore. The [32-project cutoff](api.md#explicit-partitions) is a conservative heuristic for these workloads.

#### Restricted execution platforms

We ran the [width-16 workload](#explicit-partitions) on macOS ARM64 with local MSBuild worker pipes blocked. The [previous workaround](https://github.com/keegan-caruso/msbuild-bazel/commit/2b6697a48eb790a780869686006fb3b069b407b9) set `DOTNET_PROCESSOR_COUNT=1` and used one Build node. The [restricted platform](api.md#restricted-execution-platforms) limits MSBuild nodes while leaving the processor count available to .NET.

| 273 projects, 18 partitions | One-CPU workaround | Restricted platform | Compiler tasks |
| --- | ---: | ---: | ---: |
| Entry body | 27.229 s | 22.638 s | 1 |
| Middle0 body | 39.303 s | 34.473 s | 17 |
| Shared Leaf0 body | 7.240 s | 6.889 s | 1 |
| **Three edits** | **73.772 s** | **64.000 s** | **19** |

These are single sequential runs with SDK 11.0.100 and Bazel 9.3.3 in batch mode with two jobs. The 13.2% reduction compares two ways to run in the sandbox. Unrestricted multi-node MSBuild was unavailable. All 547 layout paths and SHA-256 hashes matched on the seed and each edit. The seed trace showed concurrent branch actions. Entry Restore took 4.29 s and evaluation took 3.75 s.

To reproduce, add the restricted platform to the width-16 fixture and pass `--extra_execution_platforms=//:restricted --profile=profile.gz` to each build, saving a separate profile per edit. Leave `DOTNET_PROCESSOR_COUNT` unset. Check the overlapping `MSBuildGraph` events and compare the files in `bazel-bin/result.layout`.

#### Partition workload and graph report

After building ProjectSync in Release, run these commands from the repository root with the pinned SDK. Use new directories. Add `--restricted` to both commands on a host without MSBuild worker IPC.

```sh
python3 tests/graph_build/partition_benchmark.py /tmp/manual --shape 273 --plan manual
python3 tests/graph_build/partition_benchmark.py /tmp/whole --shape 273 --plan whole --compare /tmp/manual
python3 tests/graph_build/partition_benchmark.py /tmp/auto --shape 273 --plan auto --compare /tmp/manual
```

The harness records end-to-end wall time, Bazel profiles, executed graph actions, compiler counts, Restore, evaluation and execution times, and SHA-256 for every runtime layout file. It compares the same sequence of cumulative edits in two workspaces. Shapes 17, 73, 273 and 1057 vary branch width. `irregular` distributes 256 leaves unevenly over 16 branches. Each leaf embeds 1 MiB by default. The count printed at generation includes the fixture contract.

In a separate macOS ARM64 run with Bazel 9.3.3 in batch mode, two jobs, restricted IPC and SDK 11.0.100, 18 manual groups built all 273 projects in 135.8 s. A no-op took 3.7 s with zero compiler tasks. The table shows Bazel elapsed seconds and compiler tasks for single samples. This run applied both private-leaf edits first, followed by entry, middle and shared-leaf bodies, then their API additions.

| Edited project | Body seconds | Tasks | API seconds | Tasks |
| --- | ---: | ---: | ---: | ---: |
| Entry | 22.2 | 1 | 22.1 | 1 |
| Middle | 33.7 | 17 | 34.2 | 17 |
| Private leaf | 15.7 | 16 | 33.6 | 17 |
| Shared leaf | 6.8 | 1 | 132.7 | 273 |

With transitive project references disabled, the entry consumes implementation assemblies and copy indexes for non-leaf dependencies. Its large input closure costs time even for one compiler task.

Pass `--partition-report` to ProjectSync (also with `--check`) to print one `PROJECT_SYNC_PARTITIONS` JSON line. Version 1 reports eligibility and, for selectable graphs, a structural graph ID, sorted references, direct consumer count, transitive dependency count, depth from leaves, library and implementation requirements, and C# source counts and bytes. The compile estimate uses 100 units per project plus two per source up to 4,096 sources. These weights are heuristics. File sizes are diagnostic only. Sync outputs are unchanged by the flag.

The planner adds 420 units per action and nine per reachable external project, counting diamonds once per action. Estimated clean cost is the larger of the critical path and total work divided by parallelism. Expected edit work assumes uniform project selection, nine body changes per API change and invalidation of every consuming action for an API or implementation input change. This approximates compiler and staging work without predicting cache hits.

With SDK 11.0.100, `--kib 1` and the default settings, sync chose the whole graph for 17 projects, 10 groups for 73, 18 for both 273-project shapes and 34 for 1,057. These are planning checks only. In the separate 17-project run with 1 MiB per leaf, all 35 runtime files matched between six manual groups and the whole graph at every step. Initial wall times were 24.4 s and 19.0 s respectively, including Bazel startup. The manual run collected compiler counts through the external project path, the whole build used explicit profiling.

#### Automatic partition measurements

On the [273-project workload](#partition-workload-and-graph-report), automatic planning reproduced all 18 manual groups. With 21-character generated names a clean run took 146.54 s against 135.30 s manually. Shortening the names to nine characters on this fixture brought the clean build to 135.74 s. Entry Restore plus evaluation dropped from 13.19 s to 8.28 s. The names appear in paths used by MSBuild. Longer prefixes and different filesystems may behave differently.

For the profile we used the 18 graph actions from the 146.54 s automatic clean run, with 2,556 ms for setup and 68 ms per external project. We assigned 5,000 body edits and one API edit to Leaf1 and left every other project at nine and one. That synthetic workload favors one private library. The planner placed it in a nineteenth group.

| Case | Automatic seconds | Profiled seconds | Compiler tasks, auto / profiled |
| --- | ---: | ---: | ---: |
| Clean build | 135.74 | 138.55 | 273 / 273 |
| No-op | 3.36 | 3.48 | 0 / 0 |
| Private leaf body | 16.04 | 6.74 | 16 / 1 |
| Private leaf API | 34.83 | 36.82 | 17 / 17 |
| Entry body | 22.38 | 22.53 | 1 / 1 |
| Middle body | 34.31 | 33.67 | 17 / 16 |
| Shared leaf body | 6.78 | 6.87 | 1 / 1 |

These are single Bazel elapsed times on macOS ARM64, Bazel 9.3.3 in batch mode, restricted IPC, two jobs, SDK 11.0.100, with fresh output directories and cached downloads. Both used compact target names. We built the aggregate, diagnostics and entry layout, recording the Bazel profile and execution log without binary logs. Edits were cumulative in table order. All 547 layout files matched the manual control after each step. The sum of the seven builds fell from 253.43 s to 248.66 s (1.9%). Isolating the private leaf saved 58% on its body edit. Its API change reached the same projects and required one extra graph action (+5.7%).

#### Choosing a partition for frequent API edits

Before private reference pruning, ProjectSync compared three automatic plans on the [locked 73-project fixture](#locked-graph-partitions) on macOS ARM64. The body profile isolated Leaf1. The API profile grouped Leaf1 with its only direct consumer, Middle0, and gave the six remaining leaves their own group. The table shows wall time and compiler task count for each successive edit.

| Edit | Default (10 groups) | Body profile (11) | API profile (11) |
| --- | ---: | ---: | ---: |
| Leaf1 body | 9.62 s (8) | 5.49 s (1) | 6.31 s (2) |
| Leaf1 API | 11.83 s (9) | 12.81 s (9) | 8.61 s (3) |
| Leaf2 body, same branch | 9.53 s (8) | 8.98 s (7) | 8.49 s (6) |
| Leaf8 body, different branch | 10.06 s (9) | 10.13 s (9) | 10.20 s (9) |

All 580 workspace files matched by path and SHA-256 across plans at every revision. The app printed 80, 121, 121, 162 and 203. For the Leaf1 API edit, cumulative managed allocations across executed graph actions fell from 202.8 MB with the default plan to 106.6 MB with the pair. The body profile saved one more compilation on the body edit. The unrelated branch's compilation count stayed constant. These are individual observations with warm setup, not a clean-build comparison.

To reproduce, generate the locked fixture with `--infer-references`. Use the default mapping, then set [profile weights](api.md#profile-guided-planning) for `Leaf1/Leaf1.csproj` to 500 body and 1 API, or 9 body and 500 API. Keep all other defaults. Sync each mapping from the original sources. Add `app_graph(name="edit", profile_build=True, cache_restore=True, partitions="auto")` to the generated targets and build once before editing.

```sh
bazel --batch build //:edit --jobs=4 --local_resources=cpu=4 --extra_execution_platforms=//:restricted \
  --output_groups=+workspace,+diagnostics --action_env=DOTNET_PROCESSOR_COUNT=2 \
  --disk_cache= --remote_cache= --execution_log_json_file="$log"
```

Use a new execution log per invocation. Change Leaf1's return value from 1 to 42, add `public static int Extra() => 123;` to Leaf1, then change Leaf2 and Leaf8 from 1 to 42 in separate builds. Include only executed MSBuildGraph actions in report totals. The local launcher handled the shutdown sysctl failure as in the recovery comparison.

#### Pruning private transitive references

Repeat the [API profile](#choosing-a-partition-for-frequent-api-edits) above on the same 73-project fixture. Adding a method to Leaf1 changed neither Middle0’s public surface nor the runtime version information needed by Entry. Bazel skipped Entry and rebuilt only the group containing Leaf1 and Middle0.

| Leaf1 API edit | Graph actions | Compilations | Managed allocations | Wall time |
| --- | ---: | ---: | ---: | ---: |
| API profile at `bec17ea` | 2 | 3 | 106.6 MB | 8.61 s |
| With pruning | 1 | 2 | 58.6 MB | 5.24 s |
| With pruning and `sandbox_inputs=True` | 1 | 2 | 56.6 MB | 4.78 s |

These are single macOS ARM64 observations with Bazel 9.3.3 in batch mode and SDK 11.0.100. Allocations sum executed graph actions and do not measure peak memory. The staged run matched all 580 workspace files by path and SHA-256 through all five revisions. The direct sandbox run matched through the API edit. Both ran the app after each build.

Repeating the [HTTP cache comparison](#partition-recovery-with-bazel-http-caching) recovered all 12 split actions in a fresh output base in 4.87 s with zero compilations. The body edit compiled Leaf1 alone. The API edit compiled Leaf1 and Middle0 in separate actions in 6.42 s with 81.3 MB allocated. The 580 files matched across all three plans at each revision. This covers local loopback recovery only. Linux stable paths remain untested.

Run `python3 tests/graph_build/partitions.py --reference-inputs` to compare a diamond against a whole build. All nine cases passed locally with the cached SDK archive and restricted execution platform. Changing only the leaf file version or editing an API exposed through an intermediate library still rebuilt the app.

#### Partition contracts and direct inputs

Repeat the [API profile](#choosing-a-partition-for-frequent-api-edits) after regenerating with ProjectSync. Leave `sandbox_inputs` unset on the macOS ARM64 SDK. The 11 groups read 94 generated inputs through Bazel links, including 80 for Entry. These counts include metadata as well as DLLs. Across five revisions all 580 workspace files matched the previous control by path and SHA-256. The final API edit took 5.227 s and 57.1 MB of managed allocations for two compilations in one action. This single observation is close to the previous staged run and slower than the previous explicit direct run. It does not establish a speedup. One contract action replaces 11 staged selection actions. Compared with the previous direct path this adds a single .NET startup on a cold contract and isolates subsequent invalidation.

Run `python3 tests/graph_build/partitions.py --reference-inputs` for ten checks against an unpartitioned build. Editing the app project file and synchronizing again recompiled only the app. The run used the verified SDK archive and restricted execution platform. The previous nine cases still passed.

The [HTTP cache command](#partition-recovery-with-bazel-http-caching) now exercises the default, explicit staging with project cache settings, and the finer split. All three recovered every graph action in a fresh output base without invoking the MSBuild project store. All 580 files matched across plans at each revision. The app returned 80 before editing and 121 after both edits.

| Plan | Recovered graph actions | Body compilations | API compilations | Final HTTP store |
| --- | ---: | ---: | ---: | ---: |
| Default | 10/10 | 8 | 8 | 317.16 MB |
| Explicit staging | 10/10 | 8 | 8 | 317.28 MB |
| Default, split | 12/12 | 1 | 2 | 317.01 MB |

Single loopback runs with Bazel 9.3.3, SDK 11.0.100 and restricted IPC. The split recovered in 5.436 s. Its body and API edits took 5.373 s and 6.195 s. Other tests ran concurrently, so use these measurements for action counts and output parity. Linux stable paths, cross-host recovery and Windows remain unverified for this change.

#### Automatic runtime runfiles

On the [locked API profile](#choosing-a-partition-for-frequent-api-edits), add the following targets after regenerating. Run each binary with `bazel --batch run` and the test with `bazel --batch test --nocache_test_results`. Use the same four-job restricted platform and SDK settings as the graph build.

```starlark
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_binary", "msbuild_graph_test")
msbuild_graph_binary(name = "run_auto", graph = ":edit", project = "Entry/Entry.csproj")
msbuild_graph_binary(name = "run_copy", graph = ":edit", project = "Entry/Entry.csproj", native_runfiles = False)
msbuild_graph_test(name = "run_test", graph = ":edit", project = "Entry/Entry.csproj")
```

Both binaries and the executable test printed 80. All 149 relative paths and SHA-256 hashes matched across the three layouts. The automatic layouts linked 145 files each and retained Entry.dll, Entry.deps.json, Entry.runtimeconfig.json and Iced.dll as regular files.

| Application directory | Regular-file bytes | Allocated KiB |
| --- | ---: | ---: |
| `run_copy.runtime` | 7,658,620 | 7,736 |
| `run_auto.app` | 1,901,476 | 1,864 |

Measure allocated blocks with `du -sk bazel-bin/run_copy.runtime bazel-bin/run_auto.app`. This 76% saving covers one application directory on macOS ARM64. It excludes linked producers, the SDK, the Bazel cache and other outputs. It does not measure total physical disk savings.

The five graph revisions matched all 580 control files. The API edit compiled two projects with 56.9 MB of managed allocations in 6.78 s while other fixtures ran. The restricted host already required a single MSBuild node, so these timings cannot establish the scheduling effect on an unrestricted executor. Publication, replay and missing-output controls passed with `output_files.py`, `packaging_outputs.py` and `replay.py` in `tests/graph_build` under a clean single-node environment.

#### Calibrating a partition profile

Run the [benchmark](#partition-workload-and-graph-report) with `--plan auto` or `--plan manual` in a new directory. Example for the 273-project shape on a host with normal worker IPC follows. Add `--restricted` to both benchmark commands on a restricted host.

```sh
python3 tests/graph_build/partition_benchmark.py /tmp/training --shape 273 --plan auto
printf '%s\n' '{"Leaf1/Leaf1.csproj":{"bodyEdits":5000,"apiEdits":1}}' > /tmp/edits.json
python3 tests/graph_build/partition_profile.py /tmp/training --edits /tmp/edits.json > /tmp/profile.json
python3 tests/graph_build/partition_benchmark.py /tmp/guided --shape 273 --plan auto --profile /tmp/profile.json --compare /tmp/training
```

The helper requires complete action counts and groups that differ by at least eight external projects. It divides median group execution time evenly across members. It estimates fixed setup using groups with the fewest external inputs and staging from the change in overhead at larger closures. Costs are rounded to milliseconds. Per-project costs within a group are approximations. Supply representative edit frequencies separately. The fixture uses a fixed edit order for correctness checks. Review the resulting JSON before using it as the [profile mapping](api.md#profile-guided-planning).

#### Retained project snapshots

The same fixture ran directly through `GraphBuild.dll action` with a fresh staged workspace per call and a persistent project snapshot cache per version. After seeding each cache, three rounds repeated the four cases with new method body values. Median process times below include Restore and exclude Bazel, input staging and export actions.

| Edit | Before (s) | Split (s) | Project hits on both | Changed files |
| --- | ---: | ---: | ---: | ---: |
| Unchanged | 5.726 | 5.813 | 73/73 | 0 |
| Entry | 6.520 | 6.425 | 72/73 | 2 |
| Middle0 | 6.372 | 6.408 | 72/73 | 4 |
| Leaf0 | 6.267 | 6.219 | 72/73 | 20 |

Only the edited project compiled. Its reference assembly stayed stable, and the graph refreshed copies of the implementation DLL and PDB. The leaf edit changed 10.21 MiB across ten project directories. Every pair matched by SHA-256, and the first round also matched the fresh Bazel products. Public API edits may invalidate additional projects.

A probe-only stopwatch around the in-process `GraphPublication.Publish` call measured a median of 49.3 ms over 12 warm actions. This measures the moves and report processing. It excludes scratch cleanup and Bazel's output handling.

#### Reproduce the large graph

The default fixture has one entry point, eight middle libraries and 64 leaves. Its 577 inputs total 67,194,012 bytes including 438 C# files, 73 projects, a 1 MiB embedded resource per leaf, `global.json` and the contract. This exercises file and copy volume with small compilations. SDK and tool files are excluded.

```sh
rules="$PWD"
work=$(mktemp -d)
python3 tests/graph_build/publication_fixture.py "$work/graph" --rules "$rules"
cd "$work/graph"
measure() {
    "$rules/scripts/bazel-launcher.sh" --batch build //:entry //:sibling //:graph --jobs=2 \
        --execution_log_json_file="$work/$1.json" --profile="$work/$1.profile.gz"
}
measure seed
rm bazel-bin/graph.graph/report.json
measure repeat
for project in Entry Middle0 Leaf0; do
    python3 -c 'from pathlib import Path; import sys; p = Path(sys.argv[1]); p.write_text(p.read_text().replace("=> 1", "=> 2"))' "$project/Code.cs"
    measure "$project"
done
```

Run the same generator with `--rules` pointing at the baseline checkout in a second temporary directory. Keep the same node count and SDK for each version. Edits accumulate and only change method bodies. Use `--width` to scale project count and `--kib` to vary payload size. Compare `MSBuildGraph` and `MSBuildGraphOutput` records and hash the products after each step.

For the retained control, copy the fixture's project inputs and `global.json` into a clean `STAGE/workspace` before each call. Use absolute paths and keep `CACHE` outside `STAGE`. Run `dotnet GraphBuild.dll action STAGE/workspace CONTRACT STAGE/report.json CACHE Build` and append `--publish OUT 0` on the split revision with a fresh output directory. Increment each project's return value once per round.

### Pinned source lifecycle control

Native macOS ARM64 control (Bazel **9.3.2**) installed synthetic Git snapshots of tracked rules source, upgraded A→B, then rolled back B→A (fresh output base per phase, one shared local action cache). Consumer analyzed `msbuild_graph` with a fake SDK and built a marker action: outputs A, B, A; miss, miss, hit. Tests that declared action boundary only (not .NET compilation, graph recovery, or cross-revision project-cache compatibility; no release created).

```sh
python3 tests/tooling/source_distribution_lifecycle.py /tmp/source-lifecycle-run \
  --bazel /absolute/path/to/bazel --disk-cache /tmp/source-lifecycle-cache
```

Writes commit IDs, module files, action logs, and results; shuts down each owned Bazel server. See [pinning and rollback](api.md#pin-update-and-roll-back-the-rules).

### CI comparison controls

`runtime_recovered_tests.py --demo --test-cache=yes` measures normal CI test-result reuse (`--require-test-recovery` requires 9 remote test hits); `--initial-edit=body|api --edit-token=TOKEN` edits before a fresh worker's first build. Default `--test-cache=no` runs actual tests; HTTP cache reachability is checked first so a disconnected cache cannot silently rebuild locally.

Prepare raw inputs with `runtime_full_source.py --prepare-only`, then run `runtime_ci_raw.py --case=body|api --edit-token=TOKEN` (first scored run doubles as full-source correctness control; `--fresh-outputs` clears owned outputs and Restore files, keeping SDK/packages; native binaries and demo helpers are prepared prerequisites). Compare with `runtime_ci_compare.py --case=CASE` (requires matching contracts, edits, compiled bytes, and test outcomes; managed modes follow producer policy: raw `0644`/`0744`, Bazel `0555`, while graph recovery requires exact mode parity). Report executed tests and remote hits separately. CI demos default to top-level downloads; complete artifact verification runs outside the CI timer. See [measured CI results](#runtime-ci-demo).

For pruned source handoffs, `runtime_full_source.py --bootstrap-unused-locks` reconstructs inventory locks outside the declared graph offline (requires all declared locks; verifies retained locks stay identical; reconstructed 5 locks while preserving 260—unscored prep).

### Sync preparation

Multi-root offline sync runs each root's Restore in one native MSBuild invocation (reusing shared dep evaluation/targets; keeping root hooks and per-entry properties; single-root unchanged).

Synthetic roots sharing a 3-library chain (Linux ARM64, 4 CPUs / 6 GiB, SDK **10.0.400**, no external packages; 3 alternating pairs vs **da16128**, fresh private workspaces, medians in seconds; byte-identical JSON/Starlark, later samples run `--check`):

| Roots / projects | Offline sync before → after | With compiler qualification before → after |
| --- | ---: | ---: |
| 1 / 4 | 0.64 → 0.59 | 2.44 → 2.44 |
| 4 / 7 | 2.00 → 0.74 | 5.10 → 3.88 |
| 16 / 19 | 7.66 → 1.24 | 15.67 → 9.36 |
| 64 / 67 | 30.12 → 3.36 | 58.12 → 31.60 |

At 64 roots: offline sync **-88.8%**, qualified sync **-45.6%** (excludes SDK/runner acquisition, NuGet update, and incremental builds; isolates repeated Restore; [runtime preparation](#runtime-preparation) shows private Build as remaining cold cost).

Build each revision's `tools/ProjectSync/ProjectSync.csproj` (`-c Release -o ABSOLUTE_PAYLOAD_DIRECTORY`) with the same pinned SDK, then run (optional trailing root counts; CSV/logs in `FRESH_OUTPUT`; no qualification product reuse):

```sh
RULES_MSBUILD_DOTNET_ROOT=PINNED_SDK bash tests/project_sync/preparation_benchmark.sh \
  FRESH_OUTPUT BASELINE/ProjectSync.dll CANDIDATE/ProjectSync.dll
```

### Cached preparation

Complete `msbuild_sync(srcs = ...)` snapshots let Bazel reuse qualification across sync/check. Linux ARM64, 4 CPUs / 8 GiB, SDK **10.0.400**, Bazel **9.3.0**; same 3-library chain; 3 alternating `bazel run` pairs (median wall s, including publication/check):

| Roots / projects | Ordinary `--check` | Cached `--check` |
| --- | ---: | ---: |
| 1 / 4 | 2.580 | 0.094 |
| 16 / 19 | 9.537 | 0.087 |
| 64 / 67 | 31.887 | 0.094 |

At 67 projects: **-99.7%** with zero qualification executions. Single cold runs (including runner bootstrap, compiling all 67): **34.85 / 34.53 s** (ordinary / cached). Excludes SDK/registry acquisition; native controls confirm source bytes/membership, definitions, props, mappings, producers, and package inventories requalify while unchanged checks reuse.

```sh
RULES_MSBUILD_BAZEL=PINNED_BAZEL bash tests/project_sync/cached_preparation_benchmark.sh \
  FRESH_OUTPUT ABSOLUTE_RULES_CHECKOUT
```

Optional trailing root counts (default **1 / 16 / 64**); set `RULES_MSBUILD_TEST_REPOSITORY_CACHE` for verified acquisition cache and `SYNC_PREPARE_CACHE_URL=URL` to seed a Bazel remote cache. Relocating sources/rules, stopping producer, and running `bazel run //:sync --remote_cache=URL --disk_cache= --lockfile_mode=error -- --check` on a fresh `--output_base` recovered bootstrap and preparation in a 4-project control with zero executions and identical declarations.

#### Runtime preparation

Runtime v10.0.0, Linux ARM64, 4 CPUs / 8 GiB, SDK **10.0.400**, Bazel **9.3.0**, ~61,000 authored files, **543 configs / 481 compilation nodes** (byte-identical JSON/Starlark to ordinary sync). Isolated cold diagnostic profile with serial qualification (`28b36dc`):

| Phase | Seconds |
| --- | ---: |
| Declared source staging | 5.89 |
| Producer bindings | 5.53 |
| Workspace copy | 8.84 |
| Offline Restore | 20.84 |
| Graph evaluation | 5.88 |
| Private SDK Build | 1,362.47 |
| Sync process total | 1,413.43 |
| Public command total | 1,444.91 |

Private Build is **96.4%** of sync (totals include inventory/publication/cleanup; profile only, not paired speedup). Three unchanged checks: **3.34 / 1.98 / 0.47 s** (zero executions). Ordinary incremental timings unchanged.

32-config Pipelines control matches ordinary sync (body/API, props, mappings, lock-byte edits requalify; unchanged checks reuse; original-state remote recovery matches). JIT control verifies source-runtime reference DLL edits invalidate, restoring recovers, and all 6 upstream tests run.

Run on the source workspace retained by `runtime_downloaded_prepare.py` or `runtime_jit_public_prepare.py`:

```sh
python3 tests/graph_build/upstream/runtime_preparation_cache.py \
  SOURCE_WORKSPACE RESULTS --output-base=FRESH_BASE --cache-url=URL
```

Flags: `--controls` (Pipelines edits), `--producer-controls=SOURCE_RUNTIME` (JIT ref producer), `--profile --reference-contracts=ORDINARY_DECLARATIONS` (cold profile without repeating ordinary Build).

Stopped-producer recovery on relocated 4-CPU / 6 GiB consumer (fresh base, strict lock, no disk cache; single runs including startup/acquisition): full managed prep **17.78 s** (**144 remote hits / 0 executions**, identical declarations); runtime-bootstrap **8.14 s** (**37 hits / 0 executions**). Replayed producer profile lines are not consumer timings.

Live runtime/JIT handoff (4 CPUs / 6 GiB ARM64, SDK 10.0.400, Bazel 9.3.0, single run): prep recovered in **58.13 s** (**227 hits / 0 executions**), unchanged check **2.04 s**; all 5 native producers and managed graphs recovered remotely, 6 JIT tests ran; forced project recovery reused 9 snapshots (0 compilations) and reran 6 tests; bytes/modes matched producer and raw control (recovery qualification, not paired timing). Repeat with `--consumer --seed-report=PRODUCER_SEED` (match `--profile`); close JIT inputs via `runtime_jit_public_consumer.py PREPARED SEED OUTPUT --preparation-base=BASE`.

#### Parallel compiler qualification

Private qualification allows up to 4 MSBuild nodes (CPU-bounded; Bazel accounts 4 CPUs / 4 GiB), keeping full SDK Build and input-mutation checks. Linux ARM64, 4 CPUs / 8 GiB, SDK **10.0.400**, vs serial **28b36dc** (alternating pairs, median s; byte-identical declarations):

| Scope | Serial command | Parallel command | Serial private Build | Parallel private Build |
| --- | ---: | ---: | ---: | ---: |
| Synthetic, 17 projects, three pairs | 9.06 | 6.80 | 7.89 | 5.75 |
| Runtime Pipelines, 32 configurations, two pairs | 133.30 | 103.49 | 113.26 | 90.78 |

Pipelines: **-22.4%** command, **-19.9%** private Build (fresh outputs, fixed inputs, OS caches not reset; excludes acquisition, NuGet update, Bazel staging, and incremental builds).

Reproduce synthetic pairs (with built ProjectSync payloads):

```sh
RULES_MSBUILD_DOTNET_ROOT=PINNED_SDK python3 benchmarks/qualification.py FRESH_OUTPUT \
  --baseline-runner=BASELINE/ProjectSync.dll \
  --candidate-runner=CANDIDATE/ProjectSync.dll
```

Runtime pairs (`RULES_MSBUILD_SYNC_PROFILE=1`):

```sh
PINNED_SDK/dotnet PAYLOAD/ProjectSync.dll SOURCE PINNED_SDK/sdk/10.0.400 \
  src/libraries/System.IO.Pipelines/src/System.IO.Pipelines.csproj \
  --framework net10.0 --package-build --resolve-references --mappings mappings.json \
  --inputs INPUTS.json --runfiles RUNFILES
```

Separate full-runtime direct-CLI profile (**543 configs / 481 compilations**, identical declarations): private Build **1,016.89 s** (**95.9%** of sync), total **1,059.89 s** (vs earlier serial **1,362.47 s**; unpaired profiles; excludes Bazel staging/publication/acquisition; remote-recovery numbers above predate this).

#### Project qualification reuse

`qualification_cache = True` adds verified Restore and project snapshots inside a changed preparation action (misses run SDK targets; post-Restore evaluation/validation stay fresh; keys keep conservative dep inputs). See [configuration](api.md#compiler-selections).

##### Qualification-to-Build handoff

`seed_build_cache = True` reuses qualification's compiled products in ordinary Build snapshots. Complete managed runtime graph at `60629d1` (631 configs; Ubuntu 22.04 ARM64, 4 CPUs / 8 GiB RAM + 4 GiB swap, SDK **10.0.400**, Bazel **9.3.0**): cold qualification ran **691 Csc tasks** and seeded **563** assembly snapshots (seed verification/publication **41.11 s**); both Builds below recovered all 563 snapshots (0 misses; matching keys/manifests; separate binlog control recorded **0 Csc/Vbc calls**):

| Consumer state | Bazel wall | Restore action | Graph action | Graph runner |
| --- | ---: | ---: | ---: | ---: |
| New Restore contract | 447.84 s | 408.72 s | 36.07 s | 21.49 s |
| Restore prepared | 40.84 s | Action hit | 35.68 s | 20.91 s |

Tools/packages prepared; Bazel disk/remote caches off (local action cache kept Restore; second run changed cache URL trailing slash to force graph). Single correctness observations, not paired speedups; also declares 63 formerly omitted reviewed evaluation-item files in Build/Restore. Enable on `//:sync` with matching HTTP cache and `app_graph(linux_stable_paths = True)`; see smaller [controls](support.md#project-qualification-cache).

##### Small graph

Linux ARM64, SDK **10.0.400**, 4 CPUs / 6 GiB; 17 projects (1 consumer, 16 producers); 3 alternating unprofiled pairs with distinct edits (seeding excluded); **d1021ba** vs **59d3a79** medians:

| Edit | Fresh Restore | Restore reuse + shared hashing/materialization |
| --- | ---: | ---: |
| Body | 2.42 s | 1.65 s |
| API | 2.39 s | 1.65 s |

Both compile the same 2 projects with identical declarations. [Intermediate diagnostics](https://github.com/keegan-caruso/msbuild-bazel/blob/7eecc63/docs/performance.md#qualification-preparation-reuse) separated Restore reuse from shared hashing/replay (evaluated-state transfer alone showed no small-graph gain; cloning falls back to copies on ext4).

```sh
RULES_MSBUILD_DOTNET_ROOT=PINNED_SDK python3 benchmarks/qualification.py FRESH_OUTPUT \
  --baseline-runner=BASELINE/ProjectSync.dll \
  --candidate-runner=CANDIDATE/ProjectSync.dll \
  --cached-edits --width=16 --depth=1 --samples=3
```

Use `--profile` separately for phase diagnostics.

##### Runtime graph

Runtime v10.0.0, **543 configs / 481 cacheable projects**, SDK **10.0.400**, Linux ARM64, 4 CPUs / 8 GiB (`59d3a79`). Single direct-CLI profiles on one VM (empty local cache per HTTP row; not paired speedups):

| Case | Total | Restore replay | Private SDK Build | Csc tasks |
| --- | ---: | ---: | ---: | ---: |
| HTTP recovery | 29.99 s | 6.35 s | 3.57 s | 0 |
| HTTP + Pipelines body edit | 47.21 s | 6.66 s | 19.70 s | 7 |
| HTTP + implementation/reference API edit | 59.27 s | 7.47 s | 29.22 s | 17 |

All hit Restore and match ordinary sync JSON/Starlark byte-for-byte. Body edits add `GC.KeepAlive` in `PipeOptions`; API edits add a method in impl/ref. Evaluation **5.65–6.19 s**; source copy **2.70–6.44 s**. SDK hashed once per run; mutable inputs keep pre/post-Build byte checks.

Empty-cache seed: **1,178.71 s** (**611 Csc tasks** + publication; overlapped another VM, not paired). Local replay **31.76 s**, later original-state recovery **23.08 s** (481 hits / 0 Csc; FS cache states differ). Excludes SDK/package acquisition, Bazel staging, and scratch trims. [Earlier fresh-Restore profiles](https://github.com/keegan-caruso/msbuild-bazel/blob/d1021ba/docs/performance.md#project-qualification-reuse) keep the prior baseline.

Reproduce via `runtime_downloaded_prepare.py --slice=runtime-suites` workspace, native manifest, extracted runfiles, and all 39 `entries` from BUILD, adding `--qualification-cache OWNED_CACHE --qualification-cache-url http://cache:8080` (root `restoreReuseInputs` reviews the 2 Pipelines files; fresh cache per HTTP edit; `RULES_MSBUILD_SYNC_PROFILE=1` / `PROJECT_SYNC_CACHE` for diagnostics; keep reports out of Git).

Separate 4-project consumer (with package SDK) recovered Restore + all projects in **1.14 s** with producer stopped and no local cache (0 compilations, identical declarations/digests; RBE unqualified).

### Downloaded-SDK workflow

Runtime v10.0.0, 4 managed roots (Pipelines, Encodings.Web, Json, ComponentModel Primitives): **182 configs / 163 compilations**, **106 archives / 91 native locks**; Linux ARM64, 4 CPUs / 6 GiB, SDK **10.0.400**, Bazel **9.3.0**, default worker budgets, fresh evaluation (unprofiled wall s):

| Case | Raw MSBuild | Graph | Graph reused / compiled |
| --- | ---: | ---: | ---: |
| Cold Restore + Build | 371.24 s | 384.49 s | 0 / 163 |
| No-op | 5.94 s | 0.14 s | Whole action hit |
| Pipelines body edit | 18.36 s | 17.55 s | 158 / 5 |
| Pipelines API edit | 32.59 s | 37.93 s | 147 / 16 |

Cold: 1 run (tools/packages warm, graph bootstrap **29.27 s** separate); incremental: medians of 3 alternating pairs matching all **1,447 DLL/PDB/resource files** (instrumented controls matched **5 / 16** compiler sets; reused Restore; 3 local recoveries **5.85–7.53 s**, 163 hits / 0 compilations; cold/API overhead **+3.6% / +16.4%** without opt-in eval reuse).

Stopped-producer relocated Linux ARM64 recovery: **5.41 s** cached Restore + graph; forced graph **16.11 s** (Restore hit + **163 snapshots / 0 compilations**); both matched all **3,980 retained files/modes** (Bazel-tested app verified source-built Pipelines DLL hash and `Pipe` API). Unscored prep: package update/check **~51 s** each, offline sync/check private Build **598 s**.

Reproduce: [preparation](../tests/graph_build/upstream/runtime_downloaded_prepare.py) (`SOURCE_ARCHIVE OUTPUT`), [benchmark](../tests/graph_build/upstream/runtime_benchmark.py) (`OUTPUT/workspace RESULTS --output-base=FRESH_BASE --slice=loaded-common --samples=3 --memory-gib=6 --cold-build --trim-between-rows`), [complete remote](../tests/graph_build/upstream/runtime_complete_remote.py) (`--phase=producer --cache-url=URL`, relocate, stop producer, `--phase=consumer --seed-evidence=SEED_JSON`), and [consumer smoke](../tests/graph_build/upstream/runtime_downloaded_smoke.py) (`RUNTIME_WORKSPACE FRESH_APP --cache-url=URL`).

### SDK as a build input

The [SDK application benchmark](../tests/graph_build/sdk_benchmark.py) exercises 64 leaf libraries with 1 MiB embedded resources, eight middle libraries and one executable. Each middle library references Leaf0. Only Middle0 references Leaf1. The app reports 80 initially, 81 after editing Leaf1 and 89 after editing Leaf0. Adding a public constant to Leaf1 leaves the answer at 89. Every run checks the runtime version, number of compiler tasks on the initial build, no-op reuse, and absence of further SDK actions. `--compare` checks all 148 runtime files by name and SHA-256 for each case.

For a real source producer, see the [Linux ARM64 recipe](../tests/source_sdk/LINUX_ARM64_11.md#larger-end-to-end-test). For a repeatable consumer control, set `archive` to the pinned SDK 11.0.100 macOS ARM64 gzip or the retained Linux ARM64 VMR gzip on the corresponding host. Use the repository SDK for ProjectSync. Add `--restricted` on both calls when MSBuild worker IPC is unavailable. Use `--ordinary-restore` on both calls to disable automatic static graph Restore.

```sh
export RULES_MSBUILD_DOTNET_ROOT="$PWD/.tools/dotnet"
bash scripts/dotnet.sh build tools/ProjectSync -c Release
work=$(mktemp -d)
python3 tests/graph_build/sdk_benchmark.py "$work/plain" --archive "$archive" --plan plain
python3 tests/graph_build/sdk_benchmark.py "$work/tuned" --archive "$archive" --plan auto \
  --managed-only --compare "$work/plain"
```

Each invocation starts with a fresh Bazel output base. JSON results include wall time for the batch build, the maximum resident set from `wait4` (largest individual process, excluding concurrent totals), SDK actions, per-partition timings, compiler counts, graph product bytes excluding diagnostics, and runnable layout bytes. Sizes count each file path once and symlinks by link length. Sync, input acquisition, hashing and app execution fall outside the build timer. Add `--compact-jvm` to reproduce the historical tuned column below. The optional batch JVM uses tier 1 compilation, serial GC and a 384 MiB heap limit. Production defaults are unchanged.

#### SDK consumer measurements

macOS ARM64, SDK 11.0.100 from the pinned release archive, Bazel 9.3.3 in batch mode, two jobs, one MSBuild node per action, and ordinary Restore (`--restricted --ordinary-restore`). This compares two configurations of the rules through #288. Plain uses one graph and a full SDK. Tuned uses ten automatic partitions, split products, managed extraction and the compact batch JVM. Each column is one sequence with cumulative edits. The tuned run came first.

| Build | Plain (s) | Tuned (s) | Compiler tasks |
| --- | ---: | ---: | ---: |
| Clean | 55.81 | 70.25 | 73 → 73 |
| No-op | 5.38 | 7.51 | 0 → 0 |
| Private body | 51.12 | 14.52 | 73 → 8 |
| Shared body | 50.54 | 10.57 | 73 → 1 |
| Private API | 50.66 | 23.11 | 73 → 9 |

The five invocations took 213.52 → 125.96 s (41.0% less). The tuned configuration cost more on clean builds and no-ops. The private body edit alone recovered that cost. Peak RSS was effectively flat at 427.5 → 427.4 MiB. The two configurations differ in several ways, so these timings cannot isolate the effect of each option. An earlier control under different host load took 119.68 s clean. Use the compiler counts and file sizes as the more repeatable evidence.

The clean graph products fell from 204.22 to 66.17 MiB. The 65.59 MiB clean runnable layout matched in both configurations, including every hash after each edit. Each profile showed one SDK extraction in the initial build and none on subsequent builds. On macOS the expanded SDK shrank from 547.76 to 481.74 MiB by skipping F#. Roslyn and SDK targets require 64 symlinks into `DotnetTools`, so this archive retains those tools.

On the same warmed partitioned workspace, a no-op took 5.92 s with default JVM settings and 7.45 s with the compact JVM. Reducing the maximum heap to 192 MiB with a 32 MiB initial heap took 7.61 s. Each peaked at approximately 427 MiB RSS. Keep default JVM settings for this workload.

Static graph Restore failed with `CSSM_ModuleLoad` in the macOS sandbox. The successful pair used ordinary Restore. Bazel reported success before JVM shutdown failed on a denied `sysctl` (exit 37). These measurements used a local observer to inspect successful build reports, profiles and executable outputs despite that shutdown failure. The benchmark propagates nonzero exits.

#### Partition costs with a produced SDK

Keep automatic partitioning for mixed edits. The paired plan groups two adjacent branches per action. It wins on a clean build and reduces allocation volume, but a private body edit recompiles 17 projects instead of eight. Pairing is an explicit benchmark option.

The control is local revision `9e11e72` (rules from `30734d1` with the benchmark and counters) with automatic partitioning. All three runs used the same pinned macOS ARM64 release archive, managed SDK layout, default JVM settings, Bazel 9.3.3, two jobs and restricted single-node actions. These measure archive extraction and consumption. Linux VMR compilation is outside this comparison.

| Build | Control (s) | Automatic (s) | Paired (s) |
| --- | ---: | ---: | ---: |
| Clean | 55.14 | 48.16 | 45.70 |
| No-op | 5.62 | 5.59 | 5.78 |
| Private body | 12.93 | 11.86 | 16.39 |
| Shared body | 9.68 | 7.75 | 7.60 |
| Private API | 22.91 | 18.65 | 24.00 |
| **Total** | **106.28** | **92.01** | **99.46** |

The automatic sequence took 13.4% less time. Each column is one sequence with a fresh output base, so small differences need more samples. All 148 files matched the fresh control by SHA-256 after every step. Clean graph products stayed at 66.11 MiB and the executable layout at 65.52 MiB. The same macOS shutdown restriction and local observer applied here.

The fixture disables `EnableSourceControlManagerQueries` because the SDK otherwise embeds the enclosing checkout's revision when the output base is inside a Git worktree. The control uses the same updated fixture and allocation counter on the original rules. Generate a fresh control when comparing with older results.

| Clean build measurement | Control | Automatic | Paired |
| --- | ---: | ---: | ---: |
| SDK tree hashes | 10 | 1 | 1 |
| Restore invocations | 10 | 10 | 6 |
| Summed Restore time (s) | 11.73 | 12.28 | 9.30 |
| Owned / external project loads | 73 / 80 | 73 / 80 | 73 / 76 |
| Summed evaluation time (s) | 3.55 | 3.62 | 2.77 |
| Managed allocations during graph construction (MiB) | 745.39 | 713.11 | 639.32 |
| Largest process RSS (MiB) | 427.2 | 427.5 | 427.1 |

Action times overlap. SDK hashing took 9.92 s summed over the control partitions. The automatic plan shared one 0.97 s digest action and reused its result on all edits. This requires the same declared runner and SDK for ordinary, non-isolated selected actions. Other paths still compute or verify their own SDK identity. Direct evaluation avoids creating a mutable project for every owned node. Four paired groups each used one NuGet walk for both roots. Lower allocation volume did not translate into a measurable peak RSS reduction.

To repeat, run the first command in the control checkout and the others with the updated rules. Build ProjectSync in each checkout and keep the same absolute archive and results paths.

```sh
python3 tests/graph_build/sdk_benchmark.py "$work/control" --archive "$archive" \
  --managed-only --restricted --ordinary-restore --plan auto
for plan in auto paired; do
  python3 tests/graph_build/sdk_benchmark.py "$work/$plan" --archive "$archive" \
    --managed-only --restricted --ordinary-restore --plan "$plan" --compare "$work/control"
done
```

The Linux sampler attributes Roslyn memory to `compiler` for native `csc`, `vbc` and `VBCSCompiler` processes and their DLLs launched by `dotnet`. Earlier reports could undercount compiler RSS without changing total RSS. On macOS, `bash scripts/bazel.sh test //tests/suites:source_sdk_sdk_benchmark --nocache_test_results` passed nine cases including synthetic Linux command lines. The live Linux check was skipped.

On Linux the benchmark also samples the batch process and visible descendants from `/proc` at roughly 100 ms intervals. `processTree.bytesByRoleAtPeak` breaks down the highest concurrent RSS sample. Independent per-role maxima can occur at different times. Shared mappings can be counted repeatedly and brief processes can escape sampling. The [Linux producer recipe](../tests/source_sdk/LINUX_ARM64_11.md#larger-end-to-end-test) covers the full graph. No live Linux measurement was available for this change. In the older [Ubuntu SDK 10 trial](#source-sdk-production-and-recovery), archived guest samples peaked at 6,074 MiB across 25 processes during production and 740 MiB across 13 processes in the consumer guest. Those samples lack per-role attribution and cover a different workload.

#### SDK input selection

Before removing disposable snapshots, the combined 73-project check below passed with the managed toolchain inputs (35.84 s clean, one SDK digest). To check invalidation, add a generated file under `layout/packs/Probe.ILCompiler/` to the produced SDK files, request its target alongside the application and change only the generator content. Both local builds executed the changed generator without a single MSBuild action. This measures action reuse. The archive extraction itself still produces the original tree. Run `bash scripts/bazel.sh test //tests/suites:sdk_contracts_sdk_components` for per-file and opaque-tree controls.

#### Cache ownership in direct partitions

The same macOS ARM64 archive benchmark with `--sandbox-inputs --share-restore
--managed-only --restricted --plan auto` now skips project snapshots and the
SDK digest action. The SDK files remain declared Bazel inputs. These single
Bazel elapsed times use two jobs and the batch observer described above.

| 73 projects | With snapshots | Bazel only | Compiler tasks |
|---|---:|---:|---:|
| Clean | 35.844 s | 34.550 s | 73 |
| No-op | 2.289 s | 2.319 s | 0 |
| Branch body | 7.303 s | 7.085 s | 8 |
| Shared body | 3.626 s | 3.583 s | 1 |
| Branch API | 8.477 s | 8.105 s | 9 |
| Total | 57.539 s | 55.642 s | 91 |

All 148 runtime file hashes matched after every step. The clean layout
remained 68,704,767 bytes. The largest batch-process RSS observation across
the five cases went from 406,208,512 to 392,413,184 bytes. This excludes
concurrent child memory.

A separate instrumented rebuild of the final edit recompiled all 73 projects
in both versions and matched the edited layout hashes. Immediately before
report serialization, sum `GC.GetTotalAllocatedBytes(precise: true)` and the
file lengths under the scratch cache's `.cas` directory across the ten fresh
GraphBuild processes. Managed allocations went from 1,410,171,048 to
1,309,943,456 bytes. Temporary content payloads went from 70,283,976 bytes
to zero, with no cache directories created. This excludes hard-linked
snapshot views and manifests. The control had 73 misses and zero hits.
Instrumented elapsed time varied in the opposite direction (33.47 to
34.53 s), so treat wall-time differences as provisional.

#### Direct reads in the Bazel sandbox

For the combined mode, use `--sandbox-inputs --share-restore --managed-only --restricted --plan auto` with the pinned archive in place of `--ordinary-restore`. On macOS ARM64 the five Bazel elapsed times were 36.35, 2.27, 7.10, 3.53 and 8.27 s (57.51 s total). All 148 hashes matched the staged shared-restore fixture after each step. The same shutdown restriction applies.

On macOS ARM64, Bazel 9.3.3 ran the 73-project consumer in `processwrapper-sandbox`. The runs used the managed SDK 11.0.100 release layout, ten automatic partitions, batch mode, two jobs and ordinary Restore. The same shutdown restriction and local observer described above applied. These runs cover archive consumption. They exclude Linux source production and worker execution.

| Build | Staged 1 (s) | Direct 1 (s) | Staged 2 (s) | Direct 2 (s) |
| --- | ---: | ---: | ---: | ---: |
| Clean | 44.63 | 41.11 | 44.55 | 41.97 |
| No-op | 2.92 | 2.78 | 2.77 | 2.69 |
| Private body | 8.51 | 8.24 | 8.60 | 8.38 |
| Shared body | 4.52 | 4.48 | 4.44 | 4.45 |
| Private API | 15.50 | 14.16 | 15.97 | 14.41 |
| Total | 76.09 | 70.76 | 76.32 | 71.88 |

The mean clean time fell from 44.59 to 41.54 seconds (6.8% less). The five builds together took 6.4% less time. The two pairs ran in the order shown using fresh output bases. The first staged run used the pre-change rules. Two pairs are insufficient to establish small differences. Largest-process RSS ranged from 361.4 to 370.0 MiB with no consistent reduction.

The staged action launched `cp` once per file. The direct action used Bazel's existing links for 666 source paths across the ten partitions, including repeated project definitions and `global.json`. It copied the remaining 96 generated reference inputs inside GraphBuild. That removes 762 `cp` launches on a clean build, 66 for the private body edit, nine for the shared edit and 235 for the private API edit. Counts come from the selected input paths and action code. They exclude MSBuild's own file copies.

Every case matched all 148 runtime hashes, compiler task counts and application results. The graph products and executable layout stayed at 66.11 MiB and 65.52 MiB on the clean build. The benchmark checks the checkout for source changes and unexpected outputs outside the timer. A forced `--strategy=MSBuildGraph=local` run rejected the shared execroot before Restore and left the checkout unchanged. The [opt-in mode](api.md#direct-sandbox-inputs) requires a trusted graph. The default remains staged.

Use a fresh directory for each run and set `archive` as above. Build both ProjectSync and GraphBuild in Release for the benchmark and rejection tests.

```sh
bash scripts/dotnet.sh build tools/GraphBuild -c Release
python3 tests/graph_build/sandbox_inputs.py
python3 tests/graph_build/sdk_benchmark.py "$work/staged" --archive "$archive" \
  --managed-only --restricted --ordinary-restore --plan auto
python3 tests/graph_build/sdk_benchmark.py "$work/direct" --archive "$archive" \
  --managed-only --restricted --ordinary-restore --plan auto --sandbox-inputs --compare "$work/staged"
```

#### Retained VMR archive extraction

On macOS, the actual layout command unpacked the pinned Linux ARM64 source-built SDK archive (SHA-256 `993765849ca1f97d64ca1a157b34158b37dc75facff43d41707365dc8724ec85`). Managed extraction reduced 6,622 files to 5,514 and 1,111.85 MiB to 670.31 MiB (39.7%). All remaining paths, file hashes, modes and 332 symlink targets matched the full extraction. Counting symlinks as copies of their targets gives 1,325.12 → 883.59 MiB. The gzip archive remains 411,487,487 bytes. One local pair took 3.89 → 4.34 s, so the demonstrated benefit is smaller outputs. Linux source production and app execution with this archive were not rerun.

### Source SDK production and recovery

Single native Ubuntu 26.04 ARM64 / LLVM 18.1.8 trial (Bazel **9.3.2**) rebuilt VMR `b0f34d51fccc69fd334253924abd8d6853fad7aa` with [rules `4158b03`](https://github.com/keegan-caruso/msbuild-bazel/tree/4158b034e2917990287753f5b2805b6f47b27318). Separate declared inputs: controller SDK **10.0.400**, upstream SDK **10.0.100-rc.2.25502.107**, `Private.SourceBuilt.Artifacts.Bootstrap.tar.gz` (`47f6aea3a4688d24bcb5aee0b8b394398ae8bd7244c8ccabe938bb5dd2a19487`), generated `bootstrap.tar` (`974ca15d1498735faa9ef3fa72d85898358bbded97e68b87d1c5aa142c7078a1`), and sealed-root native archive (`1854d067717cba3afe85c01e166e2a2c7d95c4dafea89e172b69da8b536c874a`; upstream logs selected Clang 18.1.8). Config: 4 CPUs / 8 GiB, 1 Bazel job, `DOTNET_PROCESSOR_COUNT=2`, `BuildInParallel=false`.

| Phase | Wall time | Observed result |
| --- | ---: | --- |
| Upstream source build | 28 min 22.23 s | Actual `SourceSdkBuild` cache miss, SDK 10.0.100 / runtime 10.0.0 |
| Producer Bazel test, including source build | 1,826.669 s | Build and actual smoke test pass |
| Fresh read-only consumer after seed stopped | 727.782 s | All 12 recorded spawns remote hits, including producer and graph |
| Consumer body / API edits | 15.694 / 17.172 s | Graph and tests execute; SDK reused |
| Extra forced smoke test | 12.625 s | Test executes; source SDK does not rebuild |

Upstream time is nested in producer Bazel time; full guardian (prep/export/startup): **2,735.352 s**. New archive: **569,564,274 bytes**, SHA-256 `e043c131f157a4dfd8f66bfe6016b95ee301d0265b075a69b5c84dd9577c45a2`. Consumer copied declared inputs only (oracle excluded, verified against recovered archive). Both used project-cache read-only mode; only seed uploaded Bazel actions. Fixture HTTP cache (6 GiB disk / 2 GiB request limits, 1 connection): **7,431 seed PUTs**, **14,987 consumer GETs / 0 consumer PUTs**, unchanged **2,641,967,172 bytes** (serial SDK-tree downloads; no comparison with older timings).

Producer resources (1,911 samples): min available memory **1,996,292 KiB**, peak summed RSS **6,219,744 KiB** (can double-count shared pages), GNU time max RSS **2,334,916 KiB**, max guest FS **34,674,176,000 bytes** (single cold/recovery trial, not sustained or paired).

Cold consumer with [SDK 11 rules candidate `6760e9f`](https://github.com/keegan-caruso/msbuild-bazel/tree/6760e9f637e257b2c2d070c908dbbd24900a3a5a) (controller SDK 11.0.100) and this archive alone (SDK 10.0.100 / runtime 10.0.0) passed package/Razor tests and ran the published app (`SourceSdk.Package` 1.0.0, `lib/net10.0/Package.dll` SHA-256 `3fa898a68359711ef6f576b044dde2feb0a840678bfdb4eb899fc92bfd24bb10`; no component-bundle overlay or source rebuild; guest-local outputs, non-overlapping mounts). See [qualified scope](support.md#source-toolchains-and-nativeaot), [producer](../tests/source_sdk/source_action_prepare.py), [recovery driver](../tests/source_sdk/source_action_recovery.py), and [consumer scenarios](../tests/source_sdk/consumer_scenarios.py).

Compact evidence reconstruction from retained SDK 11.0.100 ARM64 producer logs: **289,986,560 bytes** full vs **81,920 bytes** compact (archive-size comparison only, not a new run/transfer timing; keeps bounded log tails, timing, and SDK info; opt into full successful logs with `--full-diagnostics`).

### Fresh .NET 11 VMR smoke-test recovery

[Linux ARM64 VMR recipe](../tests/source_sdk/LINUX_ARM64_11.md#recover-the-sdk-and-exercise-consumers) supports Bazel top-level output downloads so `//:smoke` leaves the SDK archive and compiler layouts remote.

Bazel 9.3.2, Ubuntu 26.04 ARM64, 4 CPUs / 6 GiB, same stopped source-produced SDK 11.0.100 / runtime 11.0.0 seed; 1 remote connection, no uploads/disk cache, forced test execution, fresh workspace/output base/output user root per run (timers cover Bazel invocation only; order: top-level/all, all/top-level, top-level/all):

| Pair | All outputs | Top-level outputs | Speedup |
| --- | ---: | ---: | ---: |
| 1 | 905.8 s | 74.7 s | 12.1× |
| 2 | 945.1 s | 71.9 s | 13.1× |
| 3 | 901.1 s | 71.6 s | 12.6× |

Median paired speedup: **12.6×** (all 6 ran on runtime 11.0.0 with identical SDK digest; only full-download materialized the SDK archive; fresh smoke against populated cache only—SDK production and local compilation need different inputs).

First top-level run had two identical copies of the 333 shared-framework files (launch helper + app runtime; Core **184.0 MiB**, ASP.NET Core **25.7 MiB** uncompressed); test process took **76 ms**; pairs 2–3 profiles attributed **48.93 / 48.32 s** to remote input staging starting ~21 s in (profiles do not measure wire bytes).

Pinned ARM64 .NET 11 console fixture now splits Core and ASP.NET directories: console runtime **200 files / 197,231,823 bytes** vs full **335 files / 224,128,104 bytes** uncompressed (all 200 common files match SHA-256/mode; console loads CoreLib from smaller layout, web probe loads ASP.NET Core from full layout and is rejected by smaller layout).

Historical download/launcher A/B requires the classic launcher ([pinned commands](https://github.com/keegan-caruso/msbuild-bazel/blob/7a6d573/docs/performance.md#compare-smoke-launchers)). Current recovery profile: `source_action_recovery.py --smoke-only --download-outputs=toplevel --remote-connections=8 --profile`.

#### Native debug sections and the module lockfile

The pinned VMR11 ARM64 smoke uses a stripped Core runtime. Both runtime trees contain 200 files. The original occupies 197,231,823 bytes and the stripped tree 89,668,975 bytes. CoreCLR alone falls from 46.88 to 6.71 MiB and the JIT from 19.88 to 3.20 MiB. All non-ELF files, file modes, loaded ELF section bytes and GNU build IDs matched. GNU strip normalized the initializer/finalizer array entry size in some ELF section headers. Use `//:console_runtime` for the original native debug sections.

On the retained SDK archive, the first successful strip-and-upload seed took 162.51 s, including 141.81 s in the HTTP cache upload span. Two earlier seeds at eight connections timed out uploading blobs. Seeding at one connection with `--remote_timeout=180s` completed. The read-only recovery trials used eight connections, Bazel 9.3.2, four CPUs and 6 GiB in one Ubuntu 26.04 ARM64 guest. A declared copy of the retained SDK archive replaced source production. Each trial verified the archive digest, every non-test action hit and forced execution on runtime 11.0.0.

With the same prepared install and repository caches and lockfiles disabled on both sides, the smaller runtime alone reduced median `TestRunner` remote input staging from 8.84 to 5.33 s and median invocation wall time from 14.11 to 11.42 s over three alternating pairs. Logical runfiles fell from 197,251,523 to 89,688,684 bytes (206 files in both).

For the module-lock control, three alternating `build //:smoke --nobuild` pairs used fresh analysis roots and the same prepared Bazel install and repository caches. Reading the producer lockfile with `--lockfile_mode=error` reduced median main-repository mapping from 2.28 to 0.21 s and analysis-only invocation wall time from 3.93 to 2.09 s. Reusing the install and repository caches alone with lockfiles disabled gave no consistent end-to-end gain in a separate three-pair control.

With empty install, repository, workspace and Bazel output roots for every trial, the previous smoke fixture and the new stripped, locked fixture gave these wall times. The producer was stopped and uploads and the disk action cache were disabled.

| Pair | Previous smoke | Stripped, locked smoke |
| ---: | ---: | ---: |
| 1 | 17.17 s | 13.90 s |
| 2 (reversed) | 16.44 s | 13.96 s |
| 3 | 16.67 s | 13.99 s |

Median wall time fell **16.67 → 13.96 s** and median staging **8.32 → 5.31 s**. With empty repository caches, median module mapping was **2.16 → 1.92 s**. Reproduce the optimized smoke with the [ARM64 recovery recipe](../tests/source_sdk/LINUX_ARM64_11.md#recover-the-sdk-and-exercise-consumers), adding `--remote-connections=8 --profile` to the locked recovery command.

The ARM64 source SDK smoke test uses the stripped runtime tree. See the [archived comparison with zstd packing](https://github.com/keegan-caruso/msbuild-bazel/blob/79b7f0f10b7e3a38f6b4a64e7c7b06732c2795ff/docs/performance.md#packed-runtime-recovery) for the retired experiment.

#### Retained-archive launcher and connection control

Ubuntu 26.04 ARM64, Bazel 9.3.2, 4 CPUs / 6 GiB, retained SDK 11.0.100 / runtime 11.0.0 archive (`993765849ca1f97d64ca1a157b34158b37dc75facff43d41707365dc8724ec85`), archive-copy action replacing `SourceSdkBuild`, rules at `6608ac6` (independent of source production/historical producer key). Three paired trials per launcher/connection cap (fresh workspace/output base/output user root, top-level downloads, no disk cache/uploads, forced test, all non-test actions hit HTTPS cache via UNIX-socket relay; order reversed for pair 2; profiles enabled in all trials):

| Connections | Pair | Classic wall / staging | Direct wall / staging | Wall speedup |
| ---: | ---: | ---: | ---: | ---: |
| 1 | 1 | 54.32 / 45.16 s | 30.81 / 22.81 s | 1.76× |
| 1 | 2 | 50.62 / 42.32 s | 31.11 / 22.56 s | 1.63× |
| 1 | 3 | 51.72 / 42.89 s | 30.24 / 21.77 s | 1.71× |
| 8 | 1 | 22.77 / 14.03 s | 16.21 / 8.06 s | 1.40× |
| 8 | 2 | 23.71 / 15.55 s | 16.04 / 7.74 s | 1.48× |
| 8 | 3 | 25.12 / 16.37 s | 16.06 / 7.88 s | 1.56× |

Medians: classic/direct **1.71×** (1 conn) / **1.48×** (8 conn); 1 vs 8 conn **2.13×** classic / **1.90×** direct; direct + 8 conn vs classic + 1 conn **3.22×** (**51.72 → 16.06 s** wall, **42.89 → 7.88 s** `TestRunner` staging; direct medians **30.81 / 16.06 s** wall, **22.56 / 7.88 s** staging; includes profiles and fresh Bazel install overhead; setup/extraction/seed excluded). Prefer 8 connections for this smoke setup (does not qualify other workloads or change global defaults). Logical runfiles (not wire traffic): classic **681 files / 448,503,210 bytes**, direct **341 files / 224,145,656 bytes** (both still included Core + ASP.NET Core; every trial verified cached archive digest, graph hit, and runtime 11.0.0 output). Reproduce via [pinned driver](https://github.com/keegan-caruso/msbuild-bazel/blob/7a6d573/docs/performance.md#retained-archive-launcher-and-connection-control) at `7a6d573` with rules at `6608ac6`.

### Retained source SDK consumer recovery

Ubuntu 26.04 ARM64, Bazel **9.3.2**, historical Ubuntu 22.04 source-built SDK 10.0.100 / runtime 10.0.0 archive (`dc795ffff8b6b3c2adac341c844ca71116cb2144c4c745ee2bc9f52a60836345`) declared via `msbuild_sdk` (no source producer). Cold consumer packed NuGet package, ran consumer + Razor tests, and published/ran an app. Stopped seed guest → fresh guest (empty base, uploads off, project-cache read-only, 4 CPUs / 6 GiB, 2 jobs, 1 local test, `--remote_max_connections=8`) recovered SDK layout, Pack, extraction, graph, and Publish layout over HTTP, forcing both tests. Package (`b7a4cd4fccea6be8522d63b6e97bbaa9d7d02068293004fb1a50b05e2d498773`, identity/version/DLL verified) and 4 published-file hashes matched; cache size unchanged (request-level PUTs unmeasured; prior uncapped seed hit TLS handshake timeouts). Same-host consumer control via [consumer driver](../tests/source_sdk/consumer_scenarios.py) (not producer recovery, cross-host, SDK 11, or benchmark; required guest-local workspace/outputs for archive symlinks in Apple Container).

### Reviewed evaluation reuse

163-compilation downloaded-SDK slice opting into the 2 reviewed Pipelines body/API sources (3 alternating unprofiled pairs/mode, 4 CPUs / 6 GiB, 512 MiB eval budget, HTTP project cache):

| Edit | Retained graph | Fresh graph | Raw paired with retained |
| --- | ---: | ---: | ---: |
| Body | 16.26 s | 18.84 s | 18.98 s |
| API | 31.06 s | 42.62 s | 35.85 s |

Fresh-control raw medians: **19.47 / 33.46 s**. Retention saved **2.58 / 11.55 s** vs fresh graph; retained API **-13.4%** vs paired raw. All **1,447 required files** matched; reused Restore + all 182 evaluations, compiling the same **5 / 16** projects (separate profiled controls verified compiler sets, excluded from scores). Separate API profiles: eval **1.83 → 0.22 s**, input hashing **0.92 → 0.45 s**, replay **2.05 → 1.37 s**, publication **~0.06 s** (overlapping, not paired).

Prepare: `runtime_downloaded_prepare.py SOURCE_ARCHIVE OUTPUT --evaluation-reuse`. Compare: `runtime_benchmark.py --slice=loaded-common --qualified-raw-results=PRIOR_RESULTS --evaluation-reuse --compare-fresh-evaluation --project-cache-url=URL --memory-gib=6 --samples=3 --diagnostics --trim-between-rows` (separate workspace with reviewed `EvaluationReuseInputs` and output base; enforces identical raw/graph semantics). See [evaluation contracts](api.md#graph-caching).

### Large downloaded-SDK graph

**39 roots / 543 configs / 481 compilations** (**141 package archives / 265 native locks**); runtime v10.0.0, Linux ARM64, 4 CPUs / 8 GiB, SDK **10.0.400**, Bazel **9.3.0**, HTTP project cache, 4 MSBuild nodes; 3 alternating unprofiled pairs (medians):

| Case | Raw MSBuild | Graph | Graph reused / compiled |
| --- | ---: | ---: | ---: |
| No-op | 17.89 s | 0.26 s | Whole action hit |
| Pipelines body edit | 31.65 s | 26.49 s | 475 / 6 |
| Pipelines API edit | 46.00 s | 41.39 s | 464 / 17 |

Body/API **-16.3% / -10.0%** vs raw; all **3,622 DLL/PDB/resource files** match; separate instrumented controls matched compiler sets (**6 / 17**); reused Restore + all 543 evaluations. Three local recoveries: **17.69–19.89 s** (481 hits / 0 compilations). Needs explicit **1024 MiB evaluation budget** (profile measured **676.7 MiB** managed memory; default 512 MiB retired evaluations). Single cold Restore + Build: **1086.80 s** (Restore **84.88 s**, graph **990.34 s**, excluding bootstrap; no new paired cold result; retains disposable intermediates, so file counts/edits differ from LINQ baseline). Earlier source-only prep (unpaired, outside incremental scores): NuGet update/check **147.19 / 175.91 s**, ordinary sync/check **1526.98 / 1469.58 s** (see [runtime preparation](#runtime-preparation)).

Relocated 4-CPU / 6 GiB consumer (producer stopped, default 512 MiB budget, acquisition/bootstrap separate): normal Restore + graph recovery **8.83 s**; forced graph **30.28 s** (Restore remote hit + **481 HTTP hits / 0 compilations**); both matched **10,780 retained files/modes**.

Current-code correctness refresh (8 GiB producer → stopped → 6 GiB consumer, test caching off): executed app + all 8 suites after normal remote hits and after forced **481 HTTP hits / 0 compilations**; both matched all **10,780 files/modes**, **118,952 passed / 64 skipped** cases, **96 loaded-runtime observations**, and earlier producer's full byte/mode inventory (correctness control, not paired timing).

Reproduce: `runtime_downloaded_prepare.py SOURCE_ARCHIVE OUTPUT --slice=runtime-suites --evaluation-reuse --evaluation-cache-mb=1024`, then `runtime_full_source.py`, `runtime_benchmark.py --slice=runtime-suites --qualified-raw-results=RAW_RESULTS --evaluation-reuse --samples=3 --memory-gib=8 --project-cache-url=URL --diagnostics --trim-between-rows`, `runtime_complete_remote.py` (recovery), or `runtime_recovered_tests.py WORKSPACE RESULTS --phase=producer --output-base=FRESH_BASE --cache-url=URL --host-space-path=HOST_BIND` (then relocate, stop producer, `--phase=consumer --seed-report=PRODUCER_RESULTS/seed.json`). See [runtime support](support.md#downloaded-sdk-and-runtime-sources).

#### Runtime CI demo

Recorded timings use the earlier Ubuntu 22.04 / Clang 14 producer; current setup uses Ubuntu 26.04 / Clang 18.1.8 (not re-timed).

Runtime v10.0.0 (`60629d1`), SDK **10.0.400**, Bazel **9.3.0**, runner `95368b8b…`, Linux ARM64, 4 CPUs / 6 GiB/worker, private HTTP cache, stopped producer, relocated source-only consumer, fresh output bases. Scope: **39 roots / 543 configs / 481 compilations** (source-native binaries, SDK/packages, helpers prepared; fixed version inputs; bounded slice, not full upstream CI):

| Unchanged job | Restore/build | Tests/results | Total CLI |
| --- | ---: | ---: | ---: |
| Raw MSBuild, fresh outputs | 1,030.76 s | 90.37 s, nine actual targets | 1,121.13 s |
| Bazel, download all | 32.01 s | 1.20 s, nine remote test hits | 33.21 s |
| Bazel, top-level downloads | 19.42 s | 1.01 s, nine remote test hits | 20.43 s |
| Bazel, top-level + batched layouts | 13.15 s | 0.99 s, nine remote test hits | 14.15 s |

Raw: 1 run; first two Bazel rows: medians of 3 alternating pairs (ABBAAB); batched: median of 3 fresh-base runs (excludes interphase checks). Zero executions (including Restore + 5 native producers): **309 spawns** before batching, **186** after (`msbuild_graph_layouts` replaces **124** host exports with one manifest action; matches **490 legacy files/modes**). Top-level downloads cut CLI time **-38.5%** (separate diagnostic cut overlapping remote-download spans **8.83 → 0.70 s**; optional audit downloads add **21.16–21.52 s** before / **13.94–14.38 s** after, outside CI timer).

With runner **`039b9ced…`** (parallel staging; 3 alternating fresh-worker body-build pairs; 8 GiB producer; unique body edits, **475 hits / 6 compilations**, reference bytes + **10,780 modes** preserved; tests/audits/JSON log/profiling off):

| Download policy | Median build CLI | Range |
| --- | ---: | ---: |
| All outputs | 62.11 s | 61.63–63.49 s |
| Top-level outputs | 56.61 s | 56.31–57.18 s |

Saves **5.49 s / 8.8%** by leaving expanded NuGet trees remote (separate JSON control: **57.86 s**, 0 Restore/native executions; audit selects graph, native products, and `runner` output group). Revised demo passed whole-action recovery + body edit with **9 actual test targets / 118,952 passed / 64 skipped** + restoration (matched archived raw's **3,622 compiled files**; JSON build **60.71 s**, tests **91.66 s**, targeted audit **2.12 s** whole / **0.56 s** local).

Earlier single edit observations (runner `95368b8b…`), **raw retained outputs** vs **fresh Bazel worker**:

| Edit | Raw build/publication | Bazel build | Actual tests, raw / Bazel |
| --- | ---: | ---: | ---: |
| Pipelines body | 29.88 s | 67.29 s | 89.47 / 92.75 s |
| Pipelines API | 45.20 s | 76.86 s | 93.67 / 89.11 s |

Bazel reused **475 / 464** and compiled **6 / 17** (0 Restore; all 9 test targets matched **3,622 DLL/PDB/resource files**, **118,952 passed / 64 skipped**, and **10,780 retained files/modes**; body edits preserve ref bytes; fresh-worker overhead remains significant). Separate body-edit profile (475 hits / 6 compilations): worker **39.06 s** = staging **6.00 s** + child **32.52 s** (eval **7.32 s**, Restore validation **3.30 s**, exec/recovery **18.64 s**) + verify/publish/cleanup **0.54 s** (diagnostic, overlapping).

Parallel broker staging (≤4 copies; 3 alternating isolated pairs auditing **19,319 files / 2.21 GB** outside timer): page caches dropped **5.82 → 3.89 s** (**-33.1%**); warm **1.69 → 1.36 s** (child replaced by audit; does not establish new end-to-end time). Reproduce in disposable Linux VM:

Normal test recovery needs `runtime_recovered_tests.py --phase=producer --test-cache=yes` before stopping producer (new setups seed cached tests and default to cached-CI mode requiring 9 remote hits; `--test-cache=no` forces execution).

Setup on Apple silicon Mac (Git, Python 3, Apple Container; **60 GiB free** + network for cold setup):

```sh
python3 scripts/setup-runtime-demo.py /absolute/runtime-demo
bash /absolute/runtime-demo/run.sh /tmp/runtime-demo-1
# Execute all nine targets instead of recovering test results:
bash /absolute/runtime-demo/run.sh /tmp/runtime-demo-actual --test-cache=no
# Include recovery, tests, a unique body edit, tests again and restoration:
bash /absolute/runtime-demo/run.sh /tmp/runtime-demo-2 --body-edit --test-cache=no
# Continue an interrupted setup from its frozen inputs:
python3 scripts/setup-runtime-demo.py /absolute/runtime-demo --resume
# Verify the retained handoff and remove the stopped producer VM:
python3 scripts/setup-runtime-demo.py /absolute/runtime-demo --archive-producer
```

Setup builds an Ubuntu 26.04 / Clang 18.1.8 image, records digest/package inventory, downloads verified sources/tools, updates NuGet, qualifies the 39-root graph, declares 5 native producers, composes source runtime/app + 8 suites, seeds build/test results, transfers a manifest-verified input checkpoint, stops producer, and creates an independent consumer (acquires SDK/packages/runner without building Restore/graph; private cache uses a stable alias). `setup.json`, frozen rules, checkpoint, seed, inventories, and logs stay in the setup dir (keep in durable storage; resume uses snapshot; `--archive-producer` verifies before deleting stopped VM; runs verify stopped/archived producer, use fresh bases, restore edits and delete base on success, keep on failure; existing `--test-cache=no` setups need fresh setup for cached test recovery; no GitHub CI).

Options: `--image=IMAGE@sha256:DIGEST`, `--cache-url=URL`, `--prepared-inputs=FILE --prepared-sha256=HASH` (**32 GiB free** with external cache; export via `runtime_demo_prepare.py pack --workspace=WORKSPACE --archive=INPUTS.tar.gz`).

Clean setup passed on Linux ARM64 (fresh image, downloaded sources, empty private cache, resumed after deliberate interruption, verified producer deletion): consumer recovered **309 build spawns / 0 executions** in **28.93 s**, ran all 9 targets in **91.55 s** (**118,952 passed / 64 skipped**, **10,780 files/modes**); command **122.37 s** including checks, post-run verification **1.09 s** (single observation, not paired; cold setup excluded). All 20 tooling controls passed (including archive integrity, retirement guards, post-deletion resume, and changed-seed rejection).

### Compilation model comparison

Graph/plugin is the sole backend. A retired native-batch experiment put the Pipelines closure in one action, rebuilding unchanged projects on edit. Runtime v10.0.0 (`60629d1`), **28 project paths / 42 configs / 38 compilation nodes**, SDK **10.0.400**, Bazel **9.3.0**, Linux ARM64, 4 CPUs / 6 GiB; single unprofiled CLI runs (seconds, identical configured graphs):

| Case | Raw MSBuild graph | Graph/plugin | Retired native batch |
| --- | ---: | ---: | ---: |
| Fresh Restore + Build | 225.41 | 206.38 | 220.41 |
| Pipelines body edit | 18.55 | 17.13 | 148.16 |
| Pipelines API edit | 21.96 | 21.24 | 146.78 |

Cold runs clear outputs/packages and Bazel action/worker state (acquisition, sync, bootstrap, trim unscored); edits keep local state, no remote cache/profiling/tests; raw uses MSBuild graph API with 4 nodes and stable paths; all deps source-built. All match **412 DLL/PDB/resource files** (SHA-256; body keeps ref bytes, API changes them; 0 Restore on edit). Plugin keeps 42 evaluations and rebuilds **6 / 11** projects (body binlogs: 6 `CoreCompile` in both raw and plugin); native batch rebuilds 38 main + 39 localized satellite assemblies (**8.6× / 6.9× slower**; single observations; earlier 17.5% projection did not hold; backend removed).

### Paired runtime baseline

Runtime v10.0.0 (`60629d14374c56f1cb51819049ad1fa529307f8d`): **260 paths / 543 configs / 481 compilations / 39 roots**; Linux ARM64, 4 CPUs / 8 GiB, SDK 10.0.400, Bazel 9.2.0, 4 MSBuild nodes, 1 worker; complete compiler inventories at **b3cf505**, 8192 MiB project cache, 1024 MiB eval budget (larger than [production defaults](api.md#graph-caching)). Three alternating unprofiled pairs (median wall s):

| Case | Raw MSBuild | Graph | Reused / compiled projects |
| --- | ---: | ---: | ---: |
| No-op | 17.63 s | 0.29 s | Whole Bazel action hit |
| LINQ body edit | 22.24 s | 18.11 s | 480 / 1 |
| LINQ API edit | 154.84 s | 129.83 s | 434 / 47 |

Body/API **-19% / -16%** vs raw; identical compiled sets and all **2,814 required DLL/PDB/resource files** (bytes; graph publishes read-only); reused 543 evaluations + Restore. Three local recoveries: **18.44–20.84 s** (481 hits / 0 compilations). Acquisition, seeding, priming, comparison, trimming unscored; failed attempts excluded.

Earlier paired cold Restore + Build (`8d83f0f`): graph **1061.33 s** vs raw **1056.91 s** (+0.4%, matching 3,622 then-published products; SDK/packages/bootstrap warm; predates latest contracts; no new paired cold result for complete inventories).

<a id="wider-evaluation-reuse"></a>
<a id="evaluation-correctness-controls"></a>
<a id="optional-replay-intermediates"></a>

### Improvements

| Removed work | Measured result | Scope |
| --- | --- | --- |
| Unselected compiler edges | LINQ body/API graph compiler calls fell from 146/150 to 1/47, matching raw | Complete inventories; separate profiles, not paired medians |
| Repeated evaluation | Pipelines body/API evaluation fell from 5.75/5.53 s to 1.64/1.73 s | Separate profiles; fresh project instances still required |
| Duplicate replay/publication | 808 disposable `obj` DLL/PDB files, 93 MB omitted; 2,814 required products retained | Snapshots still store and verify omitted bytes; no isolated end-to-end speedup |
| Dependency reread after replay | Hash + copy + dependency hash median 1.43 → 0.87 s | Six warm isolated pairs, 10,780 files / 697 MB |
| Duplicate preparation hash | Materialization median 1.77 → 0.59 s | Five warm isolated pairs, 8,979 files / 1.75 GB; child still verifies |
| Serial child verification | Warm/cold medians 1.23/5.37 → 0.58/3.84 s | Six warm / three cold isolated pairs; up to four hash threads |

Combined fingerprints stream JSON into `IncrementalHash` (compatibility/corruption controls passed; no material verification speedup; read-only binds/timestamps/inodes never replace byte verification). Generic sync (`4bc0cd2`) reproduced all **2,970** reviewed compiler selections (1 validation pair: 1/47 compiled, 2,814 files, 481 snapshots; extends correctness, not paired baseline).

### Complete remote-cache recovery

At **bee52f6**, relocated Linux ARM64 consumer (producer stopped, fresh bases, Bazel HTTP cache, no disk cache) recovered the 481-compilation graph (single unprofiled runs):

| Case | Wall time | Restore | Graph |
| --- | ---: | ---: | ---: |
| Whole-action recovery | 8.32 s | Remote hit | Remote hit |
| Forced graph execution | 28.99 s | Remote hit | 481 project hits / zero compilations |
| Pipelines body edit | 26.64 s | Reused | 475 hits / six compilations |
| Pipelines API edit | 39.82 s | Reused | 464 hits / 17 compilations |
| Compiler failure recovery | 31.02 s | Reused | 475 hits / six compilations |

All **9,972 retained files** matched bytes/modes (omissions verified); edits reused 543 evaluations (compiler failure reset them); spawn logs verify recovery (earlier 95.65 s Restore disabled Bazel action cache; recovery ≠ RBE). Separate stopped-producer control with Bazel action caches disabled: **481 HTTP hits / 0 compilations**, 9,972 files, **124.17 s** total (**17.06 s** profiled runner; correctness control only).

#### Source-runtime product

##### Multi-root Restore on Linux ARM64

Runtime 10.0.0 (`60629d1`), SDK 11.0.100, Bazel 9.3.3, Ubuntu 26.04 ARM64 on Apple Container with 4 CPUs and 12 GiB. The synchronized product has 172 roots, 631 configurations, 121 package archives and 320 NuGet lock files.

A diagnostic run of `//:sync` at [`770e5087`](https://github.com/keegan-caruso/msbuild-bazel/tree/770e5087) with `--action_env=RULES_MSBUILD_SYNC_PROFILE=1` took 1,226.40 s. ProjectSync took 1,209.94 s, including 39.51 s for offline Restore, 8.06 s for graph evaluation and 1,138.27 s for the private Build that qualifies compiler references. The Build accounted for 94% of tool time. This multi-target graph with custom targets requires full qualification. The cached `//:sync -- --check` took 2.72 s.

The subsequent Build previously started 172 separate `dotnet restore` commands. It now uses the same MSBuild coordinator as Sync. One sequential pair on the same prepared workspace gave these results.

| Duration | `770e5087` | Shared invocation |
| --- | ---: | ---: |
| Bazel elapsed for `//:graph_restore` | 428.00 s | 45.90 s |
| `MSBuildGraphRestore` action in the Bazel profile | 420.25 s | 39.32 s |

The 8,770 prepared file digests and modes matched, including all 1,595 declared Restore outputs. The synchronized graph, SDK digest and all 320 lock files matched. The manifest key includes the runner assembly and changes when the tool changes.

To repeat, use a disposable copy of the [prepared ARM64 product workspace](support.md#source-runtime-product-on-arm64) inside the guest. Point its `local_path_override` at each rules checkout. With the setup's saved tool environment, a fresh output base and a new profile path per run, execute the following from the workspace.

```sh
"$rules/scripts/bazel-launcher.sh" --nosystem_rc --nohome_rc --noworkspace_rc \
  --output_base="$base" build //:graph_restore --jobs=1 \
  --strategy=MSBuildGraphRestore=linux-sandbox --remote_cache= --disk_cache= --profile="$profile"
```

Compare the `Files` records in `bazel-bin/graph_restore.restore/prepared/manifest.json`. The observations share downloaded inputs and OS caches. They measure Restore separately from Sync and compilation.

A separate downstream check used a fresh output base, the same generated graph and `profile_build = True` on `app_graph`. Bazel built `//:app //:runtime_package` in 1,329.97 s with one job. Restore took 43.70 s and reproduced all 8,770 files and modes. The managed graph action took 1,116.43 s, including 1,094.71 s in MSBuild execution. The runner recorded 631 configurations and no worker reevaluations. Its 693 compiler tasks took 1,719.30 s summed across concurrent tasks.

Both tests ran with `--nocache_test_results` and passed. The app verified all 172 managed assemblies. The 22,915,795-byte runtime archive matched the [earlier ARM64 product](support.md#source-runtime-product-on-arm64) by SHA-256. This check excludes source preparation and Sync.

##### Ubuntu 26.04 / LLVM 18 qualification

Ubuntu 26.04 ARM64, 4 CPUs / 8 GiB, SDK **10.0.400**, Bazel **9.3.2**, Clang **18.1.8**. After a host interruption stopped the first final managed Build, supported resume reused all 3 native producers and finished the managed product, archive (22 MiB), and forced consumer tests:

| Phase | Observed wall time | Method / cache state |
| --- | ---: | --- |
| Initial managed preparation / qualification | 1,274.60 s | Separate initial phase; sync 1,118.92 s, sync-check 3.36 s |
| Resumed managed graph | 1,093.20 s total / 1,078.88 s execution | 563 project misses, zero hits; MSBuild execution, not pure Csc CPU time |
| Whole resumed Build stage | 1,474.28 s | Includes repeated offline 172-root Restore, managed graph above, layout/archive; native outputs cached |
| Forced consumer verification | 36.26 s | Two actual tests: app 0.2 s, runtime/product 34.2 s |

194-package compiler root passed C/C++ compile/link/run; product tests verified 172 framework members, bytes/modes, SDK-absent execution, and CoreCLR-removal rejection (no uninterrupted total or comparison to historical warm timings; see [support](support.md#complete-source-runtime-product)).

##### Complete-product Pipelines body edits

Ubuntu 26.04 ARM64 source runtime + app, SDK 11.0.100, Bazel 9.3.2, net10 source product at [rules `ae39665`](https://github.com/keegan-caruso/msbuild-bazel/tree/ae3966592cb1294d7f1af6f290ab91a8b5ab34e9). Apple Container configured 4 CPUs / 12 GiB (guest reported 5 online CPUs); fresh input-only workspace/base, seeded remote actions, remote project-cache read-only, no Bazel uploads; 1 build job, 1 local test, 1 worker/key (2 stable broker processes). Baseline populated local project cache (not cold):

| Phase | Wall time | Project-cache results |
| --- | ---: | --- |
| Baseline | 1,483.45 s | 0 hits / 563 misses |
| Five body edits | p50 88.44 s; p95 100.65 s | 554 hits / 9 misses in every edit |

Nearest-rank p95 = max of 5. Every case ran app + runtime tests (5 owner variants; 9 aggregate misses do not identify which variants missed; stable brokers, Pipelines ref DLL, native outputs, and CoreLib; each edit built a distinct impl DLL verified in normal and SDK-absent runs; private probe/marker fixture; not paired vs raw). At 0.5 s sampling: min available memory **4.89 GiB** (baseline) / **6.99 GiB** (edits), 0 OOM; max workspace + base **7.80 GiB**. [Trial harness](../tests/graph_build/upstream/README.md) inputs: mappings `cafe5a24781427a70d25e43d538969fadd21a5fe9e9047263b98ad9b23af01cf`, corrected harness `40fe40321b73286914d830843f139fd6cf9468367bc5775294f181d99235e613` ([PR #204](https://github.com/keegan-caruso/msbuild-bazel/pull/204)).

##### Historical Ubuntu 22.04 qualification

Ubuntu 22.04 ARM64, 4 CPUs / 8 GiB, SDK 10.0.400, Bazel 9.3.0; 172-assembly / 16-native-file developer runtime:

| Phase | Wall time | Cache state |
| --- | ---: | --- |
| Initial sync / sync-check | 1,200.00 / 3.46 s | Fresh qualification / retained preparation |
| Declared runtime + app build | 225.27 s | Native compilation; 563 managed project hits |
| Producer tests | 37.40 s | Two actual test executions |
| Independent build recovery | 75.70 s | 138 remote spawn hits; one local package extraction |
| Consumer tests | 6.67 s | Two actual test executions |

Stopped-producer consumer received **10,025 declared inputs** (16 MiB compressed) + rules/hashes (3 graph actions, Restore, 3 native builds, version gen hit; all **649 runtime files** and archive match; single-run control, not paired/cold speedup). Profiled replay with warm acquisition caches: **51.06 s** (source extraction **11.26 s**, package assembly **~4.2 s**). With reproducible SDK/source repos and downloader disabled: **34.63 s** (0 re-extractions vs **8.83 s** source / **5.37 s** SDK with contents cache off; overlapped validation, use extraction counts not wall times).

Source-only sync consumer (**60,958 authored/control files**, 91 MiB compressed, stopped producer): recovered prep in **35.64 s** (122 remote hits incl. `MSBuildSyncPrepare`, 0 executions, identical declarations; `sync --check` passed forbidding misses).

Cold-seed qualification profiles (HTTP project cache on, Bazel action caches off):

| Qualification case | Bazel wall | Private SDK Build | Project hits | Csc tasks |
| --- | ---: | ---: | ---: | ---: |
| Empty project-cache seed | 1,316.98 s | 1,171.65 s | 0 | 691 |
| Fresh output base, unchanged sources | 90.39 s | 3.50 s | 563 | 0 |

Fresh-base control recovered Restore in **9.43 s** without executing it (single profiles; [earlier forced-edit profiles](https://github.com/keegan-caruso/msbuild-bazel/blob/aa6749b/docs/performance.md#source-runtime-product) also changed an unused input).

Pipelines edits (3 alternating unprofiled pairs, same VM/SDK/runner, Bazel action caches off; conservative Restore keys vs 2 reviewed compiler-content exemptions; medians):

| Edit | Conservative Restore | Reviewed Restore reuse | Reduction | Csc tasks in both |
| --- | ---: | ---: | ---: | ---: |
| Body | 154.21 s | 89.65 s | 41.9% | 11 |
| Implementation/reference API | 158.53 s | 102.58 s | 35.3% | 26 |

Distinct equivalent edits; every candidate reused Restore and every baseline ran it; byte-identical JSON/Starlark; restoring sources recovered Restore + 563 projects (0 Csc). Reproduce on retained `managed/source` workspace with `qualification_cache` enabled (`--trim-between-rows` needs trim permission):

```sh
python3 benchmarks/runtime_qualification.py OWNED_RUNTIME_SOURCE FRESH_RESULTS \
  --mappings=sync-mappings.json --output-base=FRESH_BASE \
  --cache-url=http://cache:8080 --samples=3 --trim-between-rows
```

Source-runtime setup's `--cache-url` enables this; standalone prep uses `--qualification-cache` + `RULES_MSBUILD_PROJECT_CACHE_URL`. Preparation handoff: `runtime_product_recovery.py close-sync SOURCE HANDOFF/workspace --preparation-base=FRESH_BASE` (use `--experimental_remote_require_cached` on consumer).

[Recovery helper](../tests/graph_build/upstream/runtime_product_recovery.py): `close WORKSPACE HANDOFF/workspace` and `seed WORKSPACE HANDOFF/seed.json`; transfer with matching rules as `HANDOFF/rules`; stop producer; in relocated workspace run `scripts/bazel-launcher.sh` with fresh output base, `--disk_cache=`, same `--remote_cache`, `--remote_cache_async=false`, `--remote_download_outputs=all`, `--action_env=RULES_MSBUILD_PROJECT_CACHE_URL=URL`, `--strategy=MSBuildGraph=worker`, `--worker_sandboxing`; build `//:app //:runtime_package` with `--execution_log_json_file=ACTIONS`; run `check WORKSPACE RESULT --seed=HANDOFF/seed.json --actions=ACTIONS`; run `//:app_test //:runtime_test --nocache_test_results`. See [qualified Linux environment](support.md#complete-source-runtime-product).

### Bounded cache controls

- `remote_streaming.py` (macOS ARM64, SDK **10.0.400**): 8 concurrent 8 MiB fetches, store budget 2 → managed-memory growth **3,359,440 bytes** (distinct) / **2,141,080 bytes** (shared), max **2** active responses; shared needed 1 GET; interrupted body recovered on retry (excludes server/native memory and build work; not RSS budget/speedup).
- `publication_queue.py`: capture continues with 2 active publications, admission blocks at capacity, failures drain started work, concurrent distinct-key HTTP puts share 1 payload PUT (concurrency control, no wall-time claim).
- Ownership index (`bash scripts/test-managed.sh -class Observations`): **7.43 / 19.92 / 52.13 ms** at **1,000 / 4,000 / 16,000 nodes** (vs **999,000 / 15,996,000 / 255,984,000** ordered pairs in prior algorithm; operation counts, not timed baseline).
- Layout expansion (`python3 tests/analysis/runtime_layout_scaling.py`): 1,000→10,000 files and 101→1,001 selections required 3,000→30,000 prefix probes, preserving nested order (isolates prefix selection only).
- Package extraction (128 MiB uncompressed, macOS `/usr/bin/time -l`): **69,484,544 bytes** peak RSS, exact payload parity (adds temp disk I/O while removing whole-archive managed buffers; no baseline/timing claim).

### Reproduce

Sync diagnostics: `bazel run //:sync --action_env=RULES_MSBUILD_SYNC_PROFILE=1` (off by default; `PROJECT_SYNC_PROFILE` totals overlap; check exec log since remote hits replay producer lines). Match source, properties, compiler sets, packages, Restore/cache state, native products, and resources; keep profiling off for scores; report hits/misses, compiler calls, byte parity, and whether acquisition was timed; keep reports out of Git (`--trim-between-rows` for unscored thin-disk trim).

- [Preparation](../tests/graph_build/upstream/runtime_prepare.py): `python3 tests/graph_build/upstream/runtime_prepare.py SOURCE FEED WORKSPACE --slice runtime-suites --prepared-restore --resolve-references`.
- [Paired edits](../tests/graph_build/upstream/runtime_benchmark.py): matching `--qualified-raw-results RAW_RESULTS`, reviewed `--reference-bindings BINDINGS` (from [binding preparation](../tests/graph_build/upstream/runtime_reference_bindings.py)), `--samples 3 --evaluation-reuse --replay-omissions`, [six-file evaluation inventory](../tests/graph_build/upstream/runtime_evaluation_inputs.json), [LINQ edit case](../tests/graph_build/upstream/runtime_linq_edit.json).
- [Normal remote recovery](../tests/graph_build/upstream/runtime_complete_remote.py): `--phase producer --cache-url URL`, stop producer, fresh consumer `--phase consumer --seed-evidence PRODUCER/seed.json` (`--edits --evaluation-reuse` checks retention/failure reset).
- [Project-only HTTP recovery](https://github.com/keegan-caruso/msbuild-bazel/blob/a7c86358984de8c60915fca651fb8a525895a0f3/tests/graph_build/upstream/runtime_remote.py): fresh consumer/base with both Bazel action caches disabled.
- [Verification probes](../tests/graph_build/package_verification.py) and [replay probes](../tests/graph_build/replay.py): child reads, corruption, and parity.

Drivers accept `--help`. Full historical tables/commands: [versioned record](https://github.com/keegan-caruso/msbuild-bazel/blob/fa2764b55f630ae0462e836aa3163b0807f07f7f/docs/performance.md). See [support](support.md) for limits.

### Sustained catalog application

5-project package-backed catalog app (Razor/API, JSON, deps/analyzer, unit tests, static assets) on Ubuntu 26.04 ARM64, SDK **10.0.400**, Bazel **9.3.2**; guest configured 4 CPUs / 6 GiB (reported 5 online CPUs), 2 Bazel jobs, 1 local test, 1 worker/key (no source-runtime production). Five distinct body edits (reused 4 / compiled 1, ref bytes unchanged), 5 API edits (reused 1 / compiled 4, ref bytes changed), and 5 Publish runs each ran HTTP smoke + forced tests: all **33 commands** (incl. bootstrap/seed) passed, **25 forced tests**:

| Invocation | Observations | p50 | Nearest-rank p95 |
| --- | ---: | ---: | ---: |
| Body edit + app HTTP smoke | 5 | 1.435 s | 1.485 s |
| API edit + app HTTP smoke | 5 | 3.060 s | 3.225 s |
| Publish + app HTTP/static smoke, mixed initial/retained target | 5 | 1.428 s | 8.290 s |

Whole Bazel invocations (not HTTP latency; p95 = max of 5; initial Publish **8.290 s**, retained 4 runs **1.378–1.434 s**; bootstrap **62.03 s**, sync-check **3.94 s**, initial seed **8.85 s** excluded; not paired vs raw). At 0.25 s sampling: min available memory **4,966,104 KiB**, peak summed RSS **1,508,003,840 bytes** (double-counts shared pages), max boundary disk for owned consumer/base **535,314,432 bytes** (+**200,704 bytes** from first to last Publish/test cycle). Keeps 4-CPU / 6-GiB cap (does not set universal budget or close source-producer gate). Reproduce in qualified guest (fresh dir outside checkout; Build/Publish workers, no HTTP project cache):

```sh
python3 benchmarks/sustained.py OUTPUT --revision RULES_COMMIT --samples 5
```

#### Split graph runfiles

Add `--native-runfiles` to the 73-project SDK benchmark with `--plan auto
--sandbox-inputs --share-restore --managed-only`. It builds both launchers
and the reference layout, runs both, and compares every runtime file across
the seed, no-op and three edits. On macOS ARM64 with the pinned .NET 11
archive the seed layout materialized 68,704,767 bytes in 148 files. Each
read-only app staged 33,195 regular-file bytes (entry DLL and two manifests)
plus Bazel symlinks. The seed profile recorded 173 ms for layout composition
and 15–17 ms per metadata action. These are individual action durations,
excluding symlink creation, runfiles, shared host and filesystem overhead.
The benchmark builds the reference layout too, so these numbers do not
measure an end-to-end speedup.

#### Sharing the SDK and removing partition startups

Run the split graph fixture above with the pinned macOS ARM64 SDK 11.0.100
archive, `--restricted`, Bazel 9.3.3 in batch mode and two jobs. Each row
adds one change. The total includes a clean build, a no-op, Leaf1 and Leaf0
body edits and a Leaf1 API edit. Times are Bazel elapsed seconds.

| Configuration | Clean | No-op | Leaf1 | Leaf0 | API | Total |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Baseline | 36.309 | 3.255 | 7.202 | 3.876 | 8.475 | 59.117 |
| Direct SDK runfiles | 35.087 | 2.665 | 7.006 | 3.756 | 8.173 | 56.687 |
| In-process selection | 34.100 | 2.705 | 6.955 | 3.704 | 8.167 | 55.631 |
| Shared SDK layout | 34.377 | 2.414 | 6.972 | 3.518 | 8.312 | 55.593 |

Direct runfiles removed the 2.34 s `DotnetSdkRuntime` copy action. Consuming
Bazel's selection manifests inside the direct builds removed ten separate
`MSBuildGraphContract` actions and .NET startups. All ten selected contracts
matched byte for byte. Current partition builds batch contract selection in one action.

Sharing reduced `SourceSdkLayout` actions from two to one and removed
505,004,134 bytes of regular files from the target layout, excluding symlinks.
Both launchers matched all 148 reference hashes at each step, and
`bazel test //:native_test` passed. Compiler task counts remained 73, 0, 8,
1 and 9. A separate toolchain probe selected the execution layout on macOS
ARM64 and the target layout for Linux x64. It did not run Linux binaries.

Each table cell is a single observation. A second fresh run of the final
configuration took 34.336 s clean and 55.222 s total. It also verified that
both launchers used the execution SDK's exact `dotnet` file and only the
`dotnet`, `host` and `shared` roots from the SDK.

The largest per-invocation high-water mark in the table
from `wait4` moved from 391.3 to 384.9 MiB. This does not measure total
process-tree memory. The local observer required Bazel's success message
before accepting exit 37 from the macOS JVM shutdown `sysctl` denial.
The benchmark itself still rejects nonzero exits.

#### Bazel project dependencies

We reran the [same SDK fixture](#sharing-the-sdk-and-removing-partition-startups)
against `55301eb` with the same five cases, machine and shutdown handling.
The new graph uses Bazel edges and transitive `depset` providers to select
projects. No regeneration or new flags are required.

| Metric | Previous traversal | Bazel edges |
| --- | ---: | ---: |
| Configured targets on clean build | 1,567 | 1,640 |
| Clean build actions | 341 | 341 |
| Clean build | 34.325 s | 33.808 s |
| No-op | 2.380 s | 2.389 s |
| Five-case elapsed total | 57.171 s | 55.373 s |
| Largest individual RSS from `wait4` | 378.3 MiB | 379.8 MiB |

Each project added one analysis target. No extra processes or product files
were needed. One timing pair cannot establish a speedup. All ten selection
manifests and ten selected contracts matched byte for byte. The 148 runtime
file hashes matched in every case. Compiler task counts stayed at 73, 0, 8,
1 and 9.

To inspect a generated partitioned graph, run
`bazel cquery 'deps(//:grouped)' --output=label` in the fixture workspace
and look for `grouped__projects/`. The full partitioned build reached all 73
project targets. Selecting only Middle1 reached ten, including its shared
leaf. A whole build without project selection reached none.

#### Source SDK component invalidation

The opt-in .NET 11 component generator is described in
[the Linux ARM64 guide](../tests/source_sdk/LINUX_ARM64_11.md#experimental-component-producer).
A macOS Bazel fixture with a deterministic substitute controller ran four
component actions on a cold build, zero on a no-op and two after a left-branch
implementation edit. Only the left branch and SDK reran. A fresh output base
ran all four and reproduced the edited fixture digest. This measures scheduling
and isolation only. It supplies no Linux VMR timings or SDK equivalence claim.
