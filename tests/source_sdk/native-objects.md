# Check System.Native object builds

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

To use these libraries in your own probe, load
`system_native_objects` from `@rules_msbuild//msbuild/source_native:system_native.bzl`
with `name`, `prepare`, `pal_time` and `rid` as in the
[runtime example](README.md#experimental-systemnative-runtime).
The `<name>_clean` and `<name>_edit` targets expose `system_native` and
`system_native_static` output groups. Keep replacements within the original
header closure. The projection is specific to this VMR's System.Native targets
and the pinned worker tools.
