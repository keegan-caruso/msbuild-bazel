"""Fast source SDK controls and contributor script tests."""

load("@rules_shell//shell:sh_test.bzl", "sh_test")
load(":test_support.bzl", "fixture_test")

_SDK = "tests/source_sdk/"
_GRAPH = "tests/graph_build/"
_UPSTREAM = _GRAPH + "upstream/"
_FIXTURE_HOST = _GRAPH + "fixture_host.py"

_COMPONENT = [
    _FIXTURE_HOST,
    _SDK + "inventory.py",
    _SDK + "source_action_prepare.py",
    "tests/runtime/native_environment.py",
]

_BENCH = ["scripts/toolchains.json", "global.json", ".bazelversion"] + [_GRAPH + file for file in ["process_memory.py", "sdk_benchmark.py"]]
_TEMPLATES = _COMPONENT + ["//msbuild/source_sdk:source_action.bzl", "//msbuild/source_sdk:pin-linux-arm64-11.json"] + [_SDK + file for file in [
    "pin.json",
    "pin-linux-x64.json",
    "runtime_strip.bzl",
    "sdk_declarations.bzl",
    "sdk-layout-linux-arm64-11.json",
    "sdk_zstd.py",
]]
_COMPONENT_GRAPH = _TEMPLATES + [_SDK + "component_graph_prepare.py", _SDK + "component_sources.py"]
_NATIVE = ["global.json", "tests/runtime/native_driver.py", "tests/runtime/native-packages.json", "tests/runtime/native-packages-x64.json", "tests/runtime/native-packages-sdk-x64.json", "tests/runtime/native-packages-shared-x64.json", "//:native_preparation_sources", "tests/runtime/native_environment.py"]
_RECOVERY = ["scripts/shared-cache-guest-relay.py", _FIXTURE_HOST, _GRAPH + "linux_action_recovery.py"]

_INPUTS = {
    "benchmarks/measure": ["benchmarks/__init__.py", "benchmarks/measure.py", "benchmarks/snapshot.py"],
    "benchmarks/sustained": ["benchmarks/__init__.py", "benchmarks/measure.py", "benchmarks/resources.py", "benchmarks/sustained.py"],
    "source_sdk/archive_inputs": _COMPONENT,
    "source_sdk/bootstrap_preparation": [_SDK + "prepare_x64_bootstrap.py"] + [
        "scripts/source_runtime/" + file + ".py"
        for file in ["__init__", "acquisition", "common", "state"]
    ],
    "source_sdk/component_graph_prepare": _COMPONENT_GRAPH,
    "source_sdk/component_sdk11": _COMPONENT_GRAPH + _BENCH + [
        _SDK + "component_sdk11.py",
        _SDK + "test_source_action_prepare.py",
        _SDK + "component_action.bzl",
        _SDK + "component_outputs.py",
        _SDK + "evaluate_graph.py",
        "//:native_preparation_sources",
    ],
    "source_sdk/consumer_scenarios": [_FIXTURE_HOST, _SDK + "consumer_scenarios.py", _SDK + "source_action_recovery.py"],
    "source_sdk/runtime_strip": [_SDK + "runtime_strip.bzl"],
    "source_sdk/sdk_benchmark": _TEMPLATES + _BENCH,
    "source_sdk/sdk_pack_layout": ["//msbuild/source_sdk:source_action.bzl"],
    "source_sdk/sdk_zstd": _TEMPLATES + [_SDK + "test_sdk_pack_layout.py", _SDK + "test_source_action_prepare.py"],
    "source_sdk/source_action_prepare": _TEMPLATES,
    "host_tooling/cross_host_recovery": _RECOVERY + [_GRAPH + "cross_host_recovery.py", _GRAPH + "private_http_cache.py"],
    "host_tooling/linux_action_recovery": _RECOVERY,
    "host_tooling/native_environment": _NATIVE + [
        "scripts/source_runtime/__init__.py",
        "scripts/source_runtime/common.py",
        "scripts/source_runtime/recipes.py",
        "scripts/source_runtime/state.py",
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
        _FIXTURE_HOST,
        "scripts/setup-source-runtime.py",
        "scripts/shared-cache-guest-relay.py",
        _UPSTREAM + "runtime_test_documents.json",
        _UPSTREAM + "runtime_linux_outputs.json",
        "scripts/setup-runtime-demo.py",
        _UPSTREAM + "runtime.json",
        "scripts/toolchains.json",
        "examples/source-runtime-app/source.json",
        "examples/source-runtime-app/source-x64.json",
    ] + ["scripts/source_runtime/" + f + ".py" for f in ["__init__", "acquisition", "apple", "common", "containers", "linux", "native", "recipes", "state", "validation"]] + [
        _UPSTREAM + f + ".py"
        for f in ["runtime_product_inventory", "runtime_downloaded_prepare", "runtime_contract", "runtime_prepare", "runtime_source_compatibility", "runtime_feed_config", "runtime_sync_inputs"]
    ],
    "source_sdk/component_outputs": _COMPONENT + ["tests/source_sdk/component_outputs.py"],
    "source_sdk/component_sources": _COMPONENT + ["tests/source_sdk/component_sources.py"],
    "source_sdk/inventory": [_FIXTURE_HOST, _SDK + "inventory.py"],
    "source_sdk/native_overlay": [
        "tests/source_sdk/native_overlay/install.py",
        "tests/source_sdk/native_overlay/packages.json",
        "tests/source_sdk/native_overlay/packages-amd64.json",
    ],
    "source_sdk/source_action_recovery": [_FIXTURE_HOST, _SDK + "source_action_recovery.py"],
}

def contributor_tests(name = "contributor_tests"):
    """Run each module with just its declared scripts and fixtures.

    Args:
        name: Aggregate suite for all groups.
    """
    sh_test(
        name = "sdk_contracts_sdk_bootstrap",
        srcs = ["//tests/analysis:sdk_bootstrap.sh"],
        args = ["$(rootpath //tests/analysis:sdk_commands)"],
        data = [
            "//tests/analysis:sdk_commands",
            "//msbuild:graph-sandbox.sh",
            "//msbuild/private:defaults.bzl",
            "//msbuild/private:graph_execution.bzl",
            "//msbuild/private:sdk_bootstrap.bzl",
            "//msbuild/private:sync_preparation.bzl",
        ],
    )
    sh_test(
        name = "bootstrap_toolchain_pins",
        srcs = ["check_bootstrap_pins.sh"],
        data = ["//:scripts/toolchain-pins.sh"],
        size = "small",
    )
    fixture_test(
        name = "runtime_native_preparation",
        src = "tests/runtime/native_preparation_controls.py",
        data = [
            _FIXTURE_HOST,
            "//:native_preparation_sources",
            "tests/runtime/native_driver.py",
            "tests/runtime/native_environment.py",
            "tests/runtime/native_prepare.py",
            "tests/runtime/native_version.py",
        ],
    )
    suites = {
        "runtime": [":runtime_native_preparation"],
        "bootstrap": [":bootstrap_toolchain_pins"],
        "sdk_contracts": [":sdk_contracts_sdk_bootstrap"],
    }
    for key, data in _INPUTS.items():
        directory, stem = key.split("/")
        target = directory + "_" + stem
        fixture_test(
            name = target,
            src = "tests/%s/test_%s.py" % (directory, stem),
            data = data,
        )
        suites.setdefault(directory, []).append(":" + target)
    for directory, tests in suites.items():
        native.test_suite(name = directory + "_tests", tests = tests)
    native.test_suite(name = name, tests = [":" + directory + "_tests" for directory in suites])
