# Native prerequisites for the source SDK

The [SDK repository rule](../../../msbuild/source_native/repositories.bzl) combines [ARM64 overlay pins](../../../msbuild/source_native/sdk-overlay.json) with the Ubuntu 26.04 runtime catalog. Bazel verifies each Debian archive before [assembling the native tool root](../../../msbuild/source_native/assembly.bzl). Build the [source SDK example](../../../examples/source-sdk-app/README.md) to use that root.

The [AMD64 overlay pins](packages-amd64.json) record the corresponding package versions plus `libipt2`. The [x64 SDK recipe](../LINUX_X64.md) uses a separate [full catalog](../../runtime/native-packages-sdk-x64.json).

For the historical SDK 10 OCI image and its sealed probe, use the [installer, Dockerfile and commands at d72b3ecf](https://github.com/keegan-caruso/msbuild-bazel/blob/d72b3ecfd7e335b522e6abbb92aa91fe7cc92cd6/tests/source_sdk/native_overlay/README.md) together. Reproducing the recorded ARM64 archive digest requires the original immutable base and pinned APT packages. The same revision preserves the [standalone ARM64 compiler and memory probe](https://github.com/keegan-caruso/msbuild-bazel/blob/d72b3ecfd7e335b522e6abbb92aa91fe7cc92cd6/tests/runtime/environment_probe.py).
