"""Fast source SDK controls and contributor script tests."""

load(":test_support.bzl", "dotnet_test")

_COMPONENT = [
    "tests/source_sdk/inventory.py",
    "tests/source_sdk/source_action_prepare.py",
    "tests/runtime/native_environment.py",
]

_SDK = "tests/source_sdk/"
_GRAPH = "tests/graph_build/"
_UPSTREAM = _GRAPH + "upstream/"
_BENCH = ["scripts/toolchains.json", "global.json", ".bazelversion"] + [_GRAPH + file for file in ["fixture_host.py", "process_memory.py", "sdk_benchmark.py"]]
_TEMPLATES = _COMPONENT + [_SDK + file for file in [
    "pin.json",
    "pin-linux-arm64-11.json",
    "pin-linux-x64.json",
    "runtime_strip.bzl",
    "runtime_pack.bzl",
    "sdk-layout-linux-arm64-11.json",
    "sdk_zstd.py",
    "source_action.bzl",
]]
_COMPONENT_GRAPH = _TEMPLATES + [_SDK + "component_graph_prepare.py", _SDK + "component_sources.py"]
_NATIVE = ["global.json", "tests/runtime/native_driver.py", "tests/runtime/native-packages.json", "tests/runtime/native-packages-x64.json", "tests/runtime/native-packages-sdk-x64.json", "tests/runtime/native-packages-shared-x64.json", "//:native_preparation_sources", "tests/runtime/native_environment.py"]
_RECOVERY = ["scripts/shared-cache-guest-relay.py", _GRAPH + "linux_action_recovery.py"]

_INPUTS = {
    "sdk_contracts/sdk_bootstrap": ["//msbuild/private:sdk_bootstrap.bzl"],
    "sdk_contracts/sdk_components": ["//msbuild/private:sdk_components.bzl"],
    "benchmarks/measure": ["benchmarks/__init__.py", "benchmarks/measure.py", "benchmarks/run.py", "benchmarks/snapshot.py"],
    "benchmarks/sustained": ["benchmarks/__init__.py", "benchmarks/measure.py", "benchmarks/resources.py", "benchmarks/sustained.py"],
    "source_sdk/archive_inputs": _COMPONENT,
    "source_sdk/bootstrap_preparation": [_SDK + "acquire_x64.py", _SDK + "prepare_x64_bootstrap.py", _SDK + "inventory.py"],
    "source_sdk/component_graph_prepare": _COMPONENT_GRAPH,
    "source_sdk/component_sdk11": _COMPONENT_GRAPH + _BENCH + [
        _SDK + "component_sdk11.py",
        _SDK + "component_action.bzl",
        _SDK + "component_outputs.py",
        _SDK + "evaluate_graph.py",
        "//:native_preparation_sources",
    ],
    "source_sdk/consumer_scenarios": [_SDK + "consumer_scenarios.py", _SDK + "source_action_recovery.py"],
    "source_sdk/runtime_pack": [_SDK + "runtime_pack.bzl"],
    "source_sdk/runtime_strip": [_SDK + "runtime_strip.bzl"],
    "source_sdk/sdk_benchmark": _TEMPLATES + _BENCH,
    "source_sdk/sdk_pack_layout": [_SDK + "source_action.bzl"],
    "source_sdk/sdk_zstd": _TEMPLATES + [_SDK + "test_sdk_pack_layout.py"],
    "source_sdk/source_action_prepare": _TEMPLATES + [_SDK + "acquire_x64.py"],
    "source_sdk/vmr_runtime": [_SDK + "vmr_runtime.py"],
    "host_tooling/apple_container": [".bazelversion", "containers/toolchain.Dockerfile", "scripts/env.sh", "scripts/run-apple-container.sh"],
    "host_tooling/bootstrap": ["scripts/" + file for file in ["setup.sh", "env.sh", "tooling.sh", "dotnet.sh", "check.sh", "bazel-launcher.sh"]],
    "host_tooling/cross_host_recovery": _RECOVERY + [_GRAPH + "cross_host_recovery.py", _GRAPH + "private_http_cache.py"],
    "host_tooling/linux_action_recovery": _RECOVERY,
    "host_tooling/native_environment": _NATIVE + [
        "scripts/source_runtime/__init__.py",
        "scripts/source_runtime/common.py",
        "scripts/source_runtime/native.py",
        "examples/source-runtime-app/source.json",
        "examples/source-runtime-app/source-x64.json",
        "containers/runtime-demo.Dockerfile",
    ],
    "host_tooling/read_only_cache_proxy": [_GRAPH + "read_only_cache_proxy.py"],
    "host_tooling/runtime_http_recovery": _RECOVERY + [_UPSTREAM + "runtime_http_recovery.py"],
    "host_tooling/sdk_accounts": _NATIVE,
    "host_tooling/shared_cache_guest_relay": ["scripts/shared-cache-guest-relay.py"],
    "host_tooling/source_runtime": _NATIVE + [
        ".bazelversion",
        "scripts/setup-source-runtime.py",
        "scripts/shared-cache-guest-relay.py",
        _UPSTREAM + "runtime_test_documents.json",
        _UPSTREAM + "runtime_linux_outputs.json",
        "scripts/setup-runtime-demo.py",
        _UPSTREAM + "runtime.json",
        "scripts/toolchains.json",
        "examples/source-runtime-app/source.json",
        "examples/source-runtime-app/source-x64.json",
    ] + ["scripts/source_runtime/" + f + ".py" for f in ["__init__", "acquisition", "apple", "common", "linux", "native"]] + [
        _UPSTREAM + f + ".py"
        for f in ["runtime_product_inventory", "runtime_downloaded_prepare", "runtime_contract", "runtime_prepare", "runtime_source_compatibility", "runtime_feed_config", "runtime_sync_inputs"]
    ],
    "source_sdk/component_outputs": _COMPONENT + ["tests/source_sdk/component_outputs.py"],
    "source_sdk/component_sources": _COMPONENT + ["tests/source_sdk/component_sources.py"],
    "source_sdk/inventory": ["tests/source_sdk/inventory.py"],
    "source_sdk/native_overlay": [
        "tests/source_sdk/native_overlay/install.py",
        "tests/source_sdk/native_overlay/packages.json",
        "tests/source_sdk/native_overlay/packages-amd64.json",
    ],
    "source_sdk/source_action_recovery": ["tests/source_sdk/source_action_recovery.py"],
    "code_style/enforcement": [".editorconfig", "global.json", "//tools:Directory.Build.props"],
    "bootstrap/bazel_launcher": ["scripts/bazel-launcher.sh", "scripts/env.sh"],
    "bootstrap/bazel_wrapper": ["scripts/bazel.sh", "scripts/env.sh"],
    "bootstrap/toolchain_pins": ["scripts/toolchain_pins.py", "scripts/toolchain-pins.sh", "scripts/toolchains.json"],
    "ci/linux_dispatch": ["scripts/ci-linux.sh", "scripts/env.sh", "scripts/validation.sh"],
}

def contributor_tests(name = "contributor_tests"):
    """Run each module with just its declared scripts and fixtures.

    Args:
        name: Aggregate suite for all groups.
    """
    suites = {}
    for key, data in _INPUTS.items():
        directory, stem = key.split("/")
        target = directory + "_" + stem
        dotnet_test(
            name = target,
            src = "tests/%s/test_%s.py" % (directory, stem),
            data = data,
            unittest = True,
            sdk = directory == "code_style",
        )
        suites.setdefault(directory, []).append(":" + target)
    for directory, tests in suites.items():
        native.test_suite(name = directory + "_tests", tests = tests)
    native.test_suite(name = name, tests = [":" + directory + "_tests" for directory in suites])
