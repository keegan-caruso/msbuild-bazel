# Linux x64 SDK 10 bootstrap inputs

See [qualification prerequisites](README.md) for the managed driver SDK and offline setup.

For the Ubuntu 26.04 x64 SDK 10.0.100 source build, use the [historical recipe at e798193b](https://github.com/keegan-caruso/msbuild-bazel/blob/e798193bf4c18fdbcac70492c1c6138f156bb8bf/tests/source_sdk/LINUX_X64.md) and its [qualification evidence](../../docs/support.md#native-ubuntu-2604-x64-sdk). The current [Debian 13 source SDK producer](LINUX_ARM64_11.md) targets ARM64.

Acquire the three bootstrap archives with Bazelisk. Bazel caches downloads by digest. The helper checks the sizes and SHA256s in [pin-linux-x64.json](pin-linux-x64.json) before publishing each file and rejects mismatched existing files. `--verify` works offline without Bazel.

```sh
bash scripts/managed.sh tests/source_sdk/Qualification/Qualification.csproj bootstrap /path/to/fresh-acquisition --acquire
bash scripts/managed.sh tests/source_sdk/Qualification/Qualification.csproj bootstrap /path/to/fresh-acquisition --verify
```

To prepare the portable bootstrap on a connected x64 host, extract the SDK into `VMR/.dotnet` and place the raw CentOS x64 archive in `VMR/prereqs/packages/archive/` under its original filename. Use a fresh VMR matching [pin.json](pin.json).

```sh
bash scripts/managed.sh tests/source_sdk/Qualification/Qualification.csproj bootstrap /path/to/fresh-vmr
```

The upstream Restore project replaces portable packages for `linux-x64`. Keep `VMR/artifacts/log/bootstrap-inputs.json` and `prep-bootstrap.log` as evidence of the generated archive. Acquisition and Restore alone do not qualify an SDK build.

## Archived SDK 10 consumers

Use the [SDK 10 checkout](https://github.com/keegan-caruso/msbuild-bazel/tree/d72b3ecfd7e335b522e6abbb92aa91fe7cc92cd6/tests/source_sdk) for the [x64 NativeAOT publish probe](https://github.com/keegan-caruso/msbuild-bazel/blob/d72b3ecfd7e335b522e6abbb92aa91fe7cc92cd6/tests/source_sdk/native_aot_x64/README.md) and the [NoTargets source package experiment](https://github.com/keegan-caruso/msbuild-bazel/blob/d72b3ecfd7e335b522e6abbb92aa91fe7cc92cd6/tests/source_sdk/notargets_handoff.py). Run the latter from that checkout with `python3 tests/source_sdk/notargets_handoff.py --acquire NEW_INPUTS NEW_OUTPUT`. For the released NoTargets package, run `bazelisk test //tests/integration:notargets` in the current checkout on Ubuntu ARM64.
