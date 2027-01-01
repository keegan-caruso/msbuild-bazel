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

## Check selective reruns and cache recovery

Use a fresh copy of the [source SDK example](../../examples/source-sdk-app/README.md)
on the matching Debian 13 x64 or ARM64 worker. Set `components = True` and
`register = False` on the source SDK declaration. Replace its
`register_toolchains("@dotnet//:all")` line with the following declarations.
Set the same RID on both SDKs and keep the matching execution platform registered.

```starlark
dotnet.sdk(name = "stable", version = "11.0.101", platforms = ["linux-arm64"])
use_repo(dotnet, "stable")
register_toolchains("@stable//:all")
```

Run from the example root with an isolated writable action cache. The default
uses `@dotnet//:layout` and builds the VMR. To reuse a
[verified installer](README.md#qualify-native-component-edits), pass
`--layout //:baseline` to `seed`. Give that target visibility to `//native_probe`.
Use `--executor "$executor"` on `seed` to require remote
execution. Both commands accept `--jobs N` (default 2), `--repository-cache DIR`
for downloaded dependencies and `--lockfile-mode update` to populate a module
lockfile in the disposable workspace. Lockfile use defaults to `off`.

```sh
probe=../../tests/source_sdk/qualify_runtime_views.py
python3 "$probe" seed dotnet --cache "$cache"
# Disable writes to the cache and stop any execution workers before recovery.
python3 "$probe" recover dotnet --cache "$cache"
```

The probe creates `native_probe` and keeps execution logs, profiles, build
events and digests in `native_probe/evidence`. The edit must rerun the core,
web and explicit System.Native tests while keeping the JIT control, stable
host and managed test compilation cached. The tests compare mapped library
bytes with the selected native output. A missing explicit library must fail.
Recovery uses a new output base, disallows cache writes and requires every
spawn, including test results, to come from the remote cache. To check a
second client, transfer the same consumer and generated `native_probe`
package, including its receipt, without Bazel outputs.
