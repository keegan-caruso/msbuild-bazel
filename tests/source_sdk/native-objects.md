# Check System.Native object builds

For the runtime engine libraries, see [JIT and CoreCLR object builds](coreclr-objects.md).

Use a fresh disposable [source SDK consumer](../../examples/source-sdk-app/README.md)
with .NET 11.0.101 and its matching Debian 13 x64 or ARM64 execution platform.
Run from the consumer root on that worker with `$repo` set to the rules
checkout. Pass the SDK repository name without `@` and any extra Bazel build
options. The script honors `RULES_MSBUILD_BAZELISK`.

```bash
python3 "$repo/tests/source_sdk/qualify_native_objects.py" dotnet
```

The script creates a new `native_probe` package and records sandboxed local
execution logs in `native_probe/evidence`. It builds the signed sources and
compares both library files against independent CMake builds before and after
a `pal_time.c` edit. It requires zero no-op actions and only two compilations,
one archive and one shared link for each edit and revert. It does not build the
installed SDK or test remote cache recovery.

## Run tests against the edited library

Use the same RID as the source SDK producer. This example uses Linux x64.
For ARM64, set `RID` to `"linux-arm64"`. Supply the pinned VMR's
`pal_time.c` with edits that use the same headers as the original.

```starlark
load("@rules_msbuild//msbuild/source_native:system_native.bzl", "system_native_objects")
load("@rules_msbuild//msbuild/source_sdk:reassembly.bzl", "native_runtime_candidate")
load("@rules_msbuild//msbuild/source_sdk:runtime_views.bzl", "source_runtime_views")

RID = "linux-x64"

system_native_objects(
    name = "native",
    prepare = "@producer//:prepare",
    pal_time = "pal_time.c",
    rid = RID,
)

native_runtime_candidate(
    name = "candidate_runtime",
    sdk = "@producer//:layout",
    controller = "@producer//:controller",
    rid = RID,
    component = "system_native",
    baseline = ":native_clean",
    edit = ":native_edit",
)

source_runtime_views(
    name = "edited",
    layout = ":candidate_runtime",
    rid = RID,
    native_libraries = ["libSystem.Native.so"],
)
```

Keep the compiler SDK fixed and set `runtime_host = ":edited_core"` on the
framework-dependent test. See [runtime test inputs](../../docs/advanced.md#testing-a-runtime-edit-with-a-stable-sdk)
for web and component tests. The [installer limitations](README.md#experimental-systemnative-runtime)
also apply to this runtime.
