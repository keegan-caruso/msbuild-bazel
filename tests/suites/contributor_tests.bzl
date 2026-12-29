"""Fast source SDK controls and contributor script tests."""

load("@rules_shell//shell:sh_test.bzl", "sh_test")
load(":test_support.bzl", "fixture_test")

_SDK = "tests/source_sdk/"
_GRAPH = "tests/graph_build/"
_UPSTREAM = _GRAPH + "upstream/"
_FIXTURE_HOST = _GRAPH + "fixture_host.py"

_BENCH = [_GRAPH + file for file in ["process_memory.py", "benchmark_host.py"]]
_TEMPLATES = ["//msbuild/source_sdk:source_action.bzl", "//msbuild/source_sdk:pin-linux-arm64-11.json"] + [_SDK + file for file in [
    "pin.json",
    "pin-linux-x64.json",
    "runtime_strip.bzl",
    "sdk_declarations.bzl",
    "sdk-layout-linux-arm64-11.json",
    "sdk_zstd.py",
]]
_NATIVE = [
    "global.json",
    "tests/runtime/native_driver.py",
    "//msbuild/source_native:native-packages.json",
    "//msbuild/source_native:native-packages-x64.json",
    "tests/runtime/native-packages-sdk-x64.json",
    "//msbuild/source_native:native-packages-shared-x64.json",
    "//tests/runtime:native_preparation_sources",
    "tests/runtime/native_environment.py",
]
_RECOVERY = ["scripts/shared-cache-guest-relay.py", _FIXTURE_HOST, _GRAPH + "linux_action_recovery.py"]

_RUNTIME_HOST = _NATIVE + [
    ".bazelversion",
    _FIXTURE_HOST,
    "scripts/setup-source-runtime.py",
    "scripts/shared-cache-guest-relay.py",
    "scripts/toolchains.json",
    "examples/source-runtime-app/source.json",
    "examples/source-runtime-app/source-x64.json",
] + ["scripts/source_runtime/" + f + ".py" for f in ["__init__", "acquisition", "apple", "common", "containers", "linux", "native", "recipes", "state", "validation"]] + ["scripts/source_runtime/" + f + ".sh" for f in ["extract-rules", "relay", "bazel-options"]]

_INPUTS = {
    "benchmarks/measure": ["benchmarks/__init__.py", "benchmarks/measure.py", "benchmarks/snapshot.py"],
    "benchmarks/sustained": [_FIXTURE_HOST, ".bazelversion", "benchmarks/__init__.py", "benchmarks/measure.py", "benchmarks/resources.py", "benchmarks/sustained.py"],
    "source_sdk/runtime_strip": [_SDK + "runtime_strip.bzl", _SDK + "starlark_fixture.py"],
    "source_sdk/process_memory": _BENCH,
    "source_sdk/sdk_zstd": [_SDK + "test_sdk_pack_layout.py", _SDK + "starlark_fixture.py", _SDK + "sdk_zstd.py", "//msbuild/source_sdk:source_action.bzl", "//msbuild/private:sdk_layout_files.bzl"],
    "host_tooling/cross_host_recovery": _RECOVERY + [_GRAPH + "cross_host_recovery.py", _GRAPH + "private_http_cache.py"],
    "host_tooling/linux_action_recovery": _RECOVERY,
    "host_tooling/read_only_cache_proxy": [_GRAPH + "read_only_cache_proxy.py"],
    "host_tooling/runtime_http_recovery": _RECOVERY + [_UPSTREAM + "runtime_http_recovery.py"],
    "host_tooling/shared_cache_guest_relay": ["scripts/shared-cache-guest-relay.py"],
    "host_tooling/source_runtime": _RUNTIME_HOST,
}

_PREPARATION = [".bazelversion", "//:runtime_preparation_fixtures", "//tests/runtime:subset_slices.json", "//tests/graph_build:runtime_fixtures"]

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
    fixture_test(
        name = "source_sdk_sdk_benchmark",
        project = _GRAPH + "Benchmarks/Benchmarks.csproj",
        data = _BENCH + [
            ".bazelversion",
            "global.json",
            "scripts/toolchains.json",
            _FIXTURE_HOST,
            _GRAPH + "linux_action_recovery.py",
            _SDK + "sdk_declarations.bzl",
            "//msbuild/source_sdk:pin-linux-arm64-11.json",
        ],
    )
    fixture_test(
        name = "source_sdk_qualification",
        project = _SDK + "Qualification/Qualification.csproj",
        data = _TEMPLATES + _NATIVE + [
            ".bazelversion",
            "//tests/source_sdk:scenarios",
            _SDK + "test_source_action_prepare.py",
            _SDK + "test_sdk_pack_layout.py",
            _SDK + "starlark_fixture.py",
            "//msbuild/private:sdk_layout_files.bzl",
            _SDK + "patches/identitymodel-file-version.patch",
            "//msbuild/source_native:sdk-overlay.json",
            _SDK + "native_overlay/packages-amd64.json",
            "tests/runtime/native_assembly.py",
            "tests/runtime/system_bwrap.py",
            "scripts/source_runtime/__init__.py",
            "scripts/source_runtime/recipes.py",
            "scripts/source_runtime/common.py",
            "scripts/source_runtime/state.py",
        ],
    )
    fixture_test(
        name = "runtime_qualification",
        project = _UPSTREAM + "Qualification/Qualification.csproj",
        data = _PREPARATION,
    )
    fixture_test(
        name = "runtime_preparation",
        project = "tests/runtime/Preparation/Preparation.csproj",
        data = _NATIVE + _PREPARATION + [
            _UPSTREAM + "runtime_product_test.py",
            "//msbuild/private:native_toolchain.bzl",
            "tests/runtime/native_assembly.py",
            "containers/runtime-demo.Dockerfile",
            "tests/runtime/system_bwrap.py",
            "scripts/toolchains.json",
        ] + ["scripts/source_runtime/" + f + ".py" for f in ["__init__", "common", "native", "recipes", "state"]],
    )
    fixture_test(
        name = "runtime_measurement",
        project = "tests/runtime/Measurement/Measurement.csproj",
        data = [".bazelversion"],
    )
    fixture_test(
        name = "runtime_host",
        project = "tests/host_tooling/RuntimeHost/RuntimeHost.csproj",
        data = _RUNTIME_HOST + [
            "scripts/setup-runtime-demo.py",
            "tests/host_tooling/RuntimeHost/container.sh",
            "tests/host_tooling/RuntimeHost/fixture.py",
        ],
    )
    fixture_test(
        name = "application_qualification",
        project = _GRAPH + "Applications/Applications.csproj",
        data = [".bazelversion"],
    )
    suites = {
        "applications": [":application_qualification"],
        "runtime": [":runtime_host", ":runtime_measurement", ":runtime_preparation", ":runtime_qualification"],
        "source_sdk": [":source_sdk_qualification", ":source_sdk_sdk_benchmark"],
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
