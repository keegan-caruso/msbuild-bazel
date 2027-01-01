"""Fast source SDK controls and contributor script tests."""

load("@rules_shell//shell:sh_test.bzl", "sh_test")
load("//tests/source_sdk:strip_fixture.bzl", "runtime_strip_test")
load(":test_support.bzl", "fixture_test", "python_fixture_test")

_SDK = "tests/source_sdk/"
_GRAPH = "tests/graph_build/"
_UPSTREAM = _GRAPH + "upstream/"
_FIXTURE_HOST = _GRAPH + "fixture_host.py"

_TEMPLATES = ["//msbuild/source_sdk:pin-linux-11.json"] + [_SDK + file for file in [
    "pin.json",
    "pin-linux-x64.json",
    "runtime_strip.bzl",
    "sdk_declarations.bzl",
    "sdk-layout-linux-arm64-11.json",
]]
_NATIVE = [
    "global.json",
    "//msbuild:debian-trixie.sha256",
    "//tests/runtime:native_preparation_sources",
]

_INPUTS = {
    "benchmarks/measure": ["benchmarks/__init__.py", "benchmarks/measure.py", "benchmarks/snapshot.py"],
    "benchmarks/sustained": [_FIXTURE_HOST, ".bazelversion", "benchmarks/__init__.py", "benchmarks/measure.py", "benchmarks/resources.py", "benchmarks/sustained.py"],
    "source_sdk/coreclr_plan": ["//msbuild/source_native:coreclr_plan.py", "//msbuild/source_native:native_plan.py"],
    "source_sdk/native_metrics": [_SDK + "native_metrics.py", _SDK + "qualify_native_objects.py", _SDK + "qualify_runtime_views.py", _SDK + "test_runtime_views.py"],
    "source_sdk/native_plan": ["//msbuild/source_native:native_plan.py"],
    "source_sdk/runtime_views": ["//tests/source_sdk:qualify_native_objects.py", "//tests/source_sdk:qualify_runtime_views.py"],
    "source_sdk/worker_layer": ["//containers:glibc.py", "//containers:worker_layer.py"],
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
        args = ["$(rootpath //tests/analysis:sdk_commands)", "$(rootpath @test_dotnet//:dotnet)"],
        data = ["//tests/analysis:sdk_commands", "@test_dotnet//:dotnet", "@test_dotnet//:files"],
    )
    preparation = _NATIVE + _PREPARATION + [
        "//containers:worker-manifest.json",
        "//msbuild/source_runtime:10.0.16/source.json",
        "//msbuild/source_runtime:10.0.16/linux-arm64/nuget.lock.json",
        "//tests/graph_build:runtime_verifier",
        "scripts/toolchains.json",
    ]
    host = [
        ".bazelversion",
        "global.json",
        "//msbuild:debian-trixie.sha256",
        "//containers:worker-manifest.json",
        "examples/source-runtime-app/source.json",
        "scripts/toolchains.json",
        "scripts/setup-source-runtime.sh",
        "scripts/setup-runtime-demo.sh",
        "scripts/source_runtime/bazel-options.sh",
        "scripts/source_runtime/extract-rules.sh",
        "scripts/source_runtime/relay.sh",
        "tests/host_tooling/RuntimeHost/container.sh",
    ]
    for target, project, inputs in [
        ("source_sdk_sdk_benchmark", _GRAPH + "Benchmarks", [".bazelversion", "global.json", "scripts/toolchains.json", _SDK + "sdk_declarations.bzl", "//msbuild/source_sdk:pin-linux-11.json"]),
        ("source_sdk_qualification", _SDK + "Qualification", _TEMPLATES + ["global.json", ".bazelversion", "//tests/source_sdk:scenarios"]),
        ("runtime_qualification", _UPSTREAM + "Qualification", _PREPARATION),
        ("runtime_preparation", "tests/runtime/Preparation", preparation),
        ("runtime_measurement", "tests/runtime/Measurement", [".bazelversion"]),
        ("runtime_host", "tests/host_tooling/RuntimeHost", host),
        ("application_qualification", _GRAPH + "Applications", [".bazelversion", "examples/graph-editor/server.sh"]),
        ("cache_recovery", _GRAPH + "Cache", [".bazelversion"]),
    ]:
        fixture_test(name = target, project = project + "/" + project.split("/")[-1] + ".csproj", data = inputs, source_tools = target == "source_sdk_qualification")
    runtime_strip_test(name = "source_sdk_runtime_strip")
    suites = {
        "host_tooling": [":cache_recovery", ":runtime_host"],
        "applications": [":application_qualification"],
        "runtime": [":runtime_host", ":runtime_measurement", ":runtime_preparation", ":runtime_qualification"],
        "source_sdk": [":source_sdk_runtime_strip", ":source_sdk_qualification", ":source_sdk_sdk_benchmark", ":managed_SourceSdkArchiveTests", "//tests/analysis:sdk_declarations", "//tests/analysis:sdk_layouts"],
        "sdk_contracts": [":sdk_contracts_sdk_bootstrap"],
    }
    for key, data in _INPUTS.items():
        directory, stem = key.split("/")
        target = directory + "_" + stem
        python_fixture_test(
            name = target,
            src = "tests/%s/test_%s.py" % (directory, stem),
            data = data,
        )
        suites.setdefault(directory, []).append(":" + target)
    for directory, tests in suites.items():
        native.test_suite(name = directory + "_tests", tests = tests)
    native.test_suite(name = name, tests = [":" + directory + "_tests" for directory in suites])
