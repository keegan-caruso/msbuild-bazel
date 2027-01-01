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

To check per-file compilation independently, run the [System.Native object probe](native-objects.md).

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

### Paired native builds

Use `native_runtime_candidate` from the same module to stage a native component
with separate clean and edited Bazel targets. Both targets must publish the same
output groups from matching builds for the selected RID. The clean product must
match the pinned VMR installation byte for byte. The rule verifies ELF machine
types and installer paths before exposing a runtime directory.

| Component | Required native output groups | Reassembled roots |
| --- | --- | --- |
| `system_native` | `system_native`, `system_native_static` | shared |
| `jit` | `jit` | shared |
| `coreclr` | `coreclr` | shared |
| `fxr` | `fxr` | host |
| `policy` | `policy` | shared |
| `muxer` | `muxer` | dotnet |
| `host` | `muxer`, `fxr`, `policy` | dotnet, host, shared |

The optional diagnostic output group restores the installer packs and links
after staging the runtime. Framework-dependent tests skip this step.

```starlark
load("@rules_msbuild//msbuild/source_sdk:reassembly.bzl", "native_runtime_candidate")

native_runtime_candidate(
    name = "jit_runtime",
    sdk = "@producer//:layout",
    controller = "@producer//:controller",
    rid = "linux-arm64",
    component = "jit",
    baseline = ":clean_native",
    edit = ":edited_native",
)
```

Use the complete VMR for edits spanning multiple components or requiring
regenerated managed code, including ReadyToRun images.

### Qualify native component edits

Run these probes in a fresh [source SDK consumer](../../examples/source-sdk-app/README.md)
with `components = True` and the matching Debian 13 worker. Use
`linux-x64` with `source_build_x64_platform`, or `linux-arm64` with
`source_build_platform`. Set `repo` to the rules checkout. The host probe
rebuilds the muxer, hostfxr and hostpolicy with a controlled change to
`hostmisc/trace.c`. It runs the original C# compiler with the edited runtime
and checks the loader trace with ReadyToRun disabled.

```sh
python3 "$repo/tests/source_sdk/qualify_native_components.py" dotnet host
```

For `jit` or `coreclr`, first run the matching object qualification in the
same disposable consumer. Replace `host` above with the component name.
The probe temporarily reapplies the recorded source edit, checks the loaded
runtime against the independent edited digest, and restores the original
source. Logs and checksums are in `verify_<component>/evidence`.

To reuse a verified installer, place its archive beside the consumer's
`BUILD.bazel` and declare a target there. Pass `--baseline=//:baseline` to
the component or installer probe. The signed VMR inputs still come from the
source SDK producer.

```starlark
load("@rules_msbuild//msbuild/source_sdk:reassembly.bzl", "native_sdk_baseline")

native_sdk_baseline(
    name = "baseline",
    archive = "sdk.tar.gz",
    sha256 = "REPLACE_WITH_VERIFIED_INSTALLER_SHA256",
    rid = "linux-arm64",
    visibility = ["//visibility:public"],
)
```

### Compare a System.Native edit against a clean rebuild

For an automated check in the same kind of disposable consumer, run

```sh
python3 "$repo/tests/source_sdk/qualify_native_installer.py" dotnet
```

The probe runs `prepare`, `candidate`, `relinked`, `fresh` and `compare`
sequentially, with a two-hour timeout per Bazel invocation. To run one phase
at a time, pass `--phase=<name>` in that order. Keep the same output base and
options across phases. Without a verified baseline, budget for three SDK
builds, including the original installer. Evidence is in
`installer_probe/evidence`.

The following manual check requires a component producer. Use the same
`pal_time.c` edit as the runtime target. It builds the edited VMR twice.
A staged build supplies the four statically linked consumers. An independent
whole build supplies the reference installer. The comparison takes all other
files from the diagnostic layout, checks every regular file, mode and link
target, and emits a report only. A successful comparison applies to that edit
and RID only. Run `bazelisk build :check_runtime_sdk --jobs=1` with a fresh
output base and empty build caches when measuring independent rebuilds.

```starlark
load("@rules_msbuild//msbuild/source_sdk:native_parity.bzl", "system_native_parity")

system_native_parity(
    name = "check_runtime_sdk",
    diagnostic = ":candidate_runtime_diagnostic",
    prepare = "@producer//:prepare",
    controller = "@producer//:controller",
    pal_time = "pal_time.c",
    rid = "linux-x64",
)
```
