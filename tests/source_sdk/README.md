# Source SDK qualification

Use [examples/source-sdk-app](../../examples/source-sdk-app/README.md) for Debian 13 builds and [LINUX_ARM64_11.md](LINUX_ARM64_11.md) for archive, zstd, component-comparison, and benchmark runs. Historical Ubuntu 26.04 x64 SDK 10.0.100 instructions live at [`e798193b`](https://github.com/keegan-caruso/msbuild-bazel/blob/e798193bf4c18fdbcac70492c1c6138f156bb8bf/tests/source_sdk/LINUX_X64.md).

## Run qualification scenarios

```bash
driver=(bash scripts/managed.sh tests/source_sdk/Qualification/Qualification.csproj)
"${driver[@]}" self-test
"${driver[@]}" prepare "$work/workspace" # add --architecture=x64 for a Debian 13 x64 worker
"${driver[@]}" scenarios "$work/consumers" --workspace="$work/workspace" --output-base="$work/base" --require-source-reuse
"${driver[@]}" recover "$work/workspace" "$work/recovery" --cache="$cache" --seed-output-base="$work/base"
```

## Language checks (full or `--split-fsharp`)

```bash
"${driver[@]}" fsharp "$work/fs" --cache-url="$cache"
"${driver[@]}" vb "$work/vb" --cache-url="$cache"
```

Other subcommands: `inventory VMR REPORT [--architecture=x64]`, `bootstrap DIRECTORY --acquire|--verify`, and `compare FIRST SECOND REPORT`.

## Experimental System.Native runtime

On a matching Debian 13 worker, use the VMR SDK producer as a baseline and supply
one edited `src/runtime/src/native/libs/System.Native/pal_time.c` file from the
pinned VMR checkout. Select the same `rid` as the producer.

```starlark
load("@rules_msbuild//msbuild/source_sdk:reassembly.bzl", "system_native_sdk")

system_native_sdk(
    name = "candidate_runtime",
    sdk = "@producer//:layout",
    prepare = "@producer//:prepare",
    controller = "@producer//:controller",
    rid = "linux-x64",
    pal_time = "pal_time.c",
)
```

Use `:candidate_runtime` as the layout of a framework-dependent execution
runtime. The rule checks the unedited shared and static libraries against the
installed SDK before staging the edit. A mismatch stops the build.

For inspection, `bazelisk build :candidate_runtime_diagnostic --output_groups=diagnostic`
also materializes both shared library copies, the static library, runtime pack
links and installer modes. Four products retain statically linked code from the
original build — `singlefilehost`, `ilc`, `libaspnetcoretools.so` and
`libdotnet-aot.so`. Keep that diagnostic layout out of compiler toolchains and
distributions. Build the full VMR for an SDK or for changes outside this probe.
