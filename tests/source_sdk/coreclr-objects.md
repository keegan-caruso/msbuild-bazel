# Check JIT and CoreCLR object builds

Use a disposable copy of the [source SDK example](../../examples/source-sdk-app/README.md)
on the matching Debian 13 x64 or ARM64 worker. Run from the example root
with `$repo` pointing to the rules checkout. Supply the source SDK repository
name without `@`. Both probes honor `RULES_MSBUILD_BAZELISK` and take extra
Bazel options after the component name.

```sh
python3 "$repo/tests/source_sdk/qualify_coreclr_objects.py" dotnet jit
python3 "$repo/tests/source_sdk/qualify_coreclr_objects.py" dotnet coreclr
```

Each probe creates a new package and saves Bazel execution logs, build events,
the edited source and its library digest under `<component>_probe/evidence`.
It compares the original and edited shared libraries with independent Ninja
builds. A no-op must execute no actions. The edit and revert must each compile
one object and relink one library. The probe leaves the source reverted.

| Component | Replacement relative to `src/runtime/src/coreclr/` | Library |
| --- | --- | --- |
| `jit` | `jit/abi.cpp` | `libclrjit.so` |
| `coreclr` | `vm/array.cpp` | `libcoreclr.so` |

## Use the edited library

For a framework-dependent execution runtime, use the same RID and source SDK
producer for the object and runtime rules. The JIT example below uses Linux
x64. For Linux ARM64 set `RID` to `"linux-arm64"`. To edit CoreCLR use
`component = "coreclr"` in both rules and supply `array.cpp`.

```starlark
load("@rules_msbuild//msbuild/source_native:coreclr.bzl", "coreclr_objects")
load("@rules_msbuild//msbuild/source_sdk:reassembly.bzl", "native_runtime_candidate")

RID = "linux-x64"

coreclr_objects(
    name = "native",
    component = "jit",
    prepare = "@dotnet//:prepare",
    replacement = "abi.cpp",
    rid = RID,
)

native_runtime_candidate(
    name = "candidate_runtime",
    baseline = ":native_clean",
    component = "jit",
    controller = "@dotnet//:controller",
    edit = ":native_edit",
    rid = RID,
    sdk = "@dotnet//:layout",
)
```

`:native_original` exposes the pinned source. Keep the replacement within
the original header dependencies. The configure action builds generated
sources, precompiled headers and support archives. Bazel compiles the objects
linked directly into the selected library. The two whole-library reference
targets `:native_reference_clean` and `:native_reference_edit` are independent
checks. The runtime rule also checks the original against the installed SDK
before staging the edit. Keep the [compiler SDK fixed](../../docs/advanced.md#testing-a-runtime-edit-with-a-stable-sdk)
for runtime tests. Use the full VMR build for distribution.
