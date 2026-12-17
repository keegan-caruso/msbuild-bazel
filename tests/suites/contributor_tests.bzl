"""Fast source SDK controls and contributor script tests."""

load(":test_support.bzl", "dotnet_test")

_COMPONENT = [
    "tests/source_sdk/inventory.py",
    "tests/source_sdk/source_action_prepare.py",
    "tests/runtime/native_environment.py",
]

_INPUTS = {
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
        name: Aggregate suite for all four groups.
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
