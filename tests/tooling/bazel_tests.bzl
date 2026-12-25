"""Offline tooling checks with a separate runfiles closure per test module."""

load("//tests/suites:test_support.bzl", "dotnet_test")

_UPSTREAM = "tests/graph_build/upstream/"

_RUNTIME_COMMON = [
    "scripts/source_runtime/__init__.py",
    "scripts/source_runtime/common.py",
]

_PRODUCT = [
    _UPSTREAM + "runtime_host.py",
    _UPSTREAM + "runtime_prepare.py",
    _UPSTREAM + "runtime_product_declarations.py",
    _UPSTREAM + "runtime_product_test.py",
    "tests/runtime/system_bwrap.py",
]

_RECIPES = [
    "examples/source-runtime-app/source-x64.json",
    "examples/source-runtime-app/source.json",
]

_TESTS = {
    "test_case_names": ["tests/runtime/case_names.py"],
    "test_desktop_harness": ["tests/graph_build/desktop_harness.py", "tests/graph_build/fixture_host.py"],
    "test_fixture_cleanup": ["tests/graph_build/fixture_host.py"],
    "test_graph_editor": ["examples/graph-editor/export.py"],
    "test_jit_handoff": [_UPSTREAM + "runtime_jit_public_consumer.py"],
    "test_native_assembly": [
        "scripts/assemble-native-toolchain.py",
        "tests/runtime/native_environment.py",
    ],
    "test_runtime_ci_measurement": [
        _UPSTREAM + "runtime_benchmark.py",
        _UPSTREAM + "runtime_ci_compare.py",
        _UPSTREAM + "runtime_ci_raw.py",
        _UPSTREAM + "runtime_full_source.py",
        _UPSTREAM + "runtime_prepare.py",
        _UPSTREAM + "runtime_recovered_tests.py",
        _UPSTREAM + "runtime_root_properties.py",
        _UPSTREAM + "runtime_suite_verify.py",
        "tests/runtime/case_names.py",
    ],
    "test_runtime_demo_lifecycle": _RUNTIME_COMMON + ["scripts/setup-runtime-demo.py"],
    "test_runtime_demo_setup": [
        _UPSTREAM + "runtime_demo_prepare.py",
        _UPSTREAM + "runtime_prepare.py",
    ],
    "test_runtime_product_recovery": _RUNTIME_COMMON + [
        _UPSTREAM + "runtime_complete_remote.py",
        _UPSTREAM + "runtime_jit_public_consumer.py",
        _UPSTREAM + "runtime_product_recovery.py",
        _UPSTREAM + "runtime_qualify.py",
    ],
    "test_runtime_reference_packs": _PRODUCT + _RECIPES + [
        "examples/source-runtime-app/App.csproj",
        "examples/source-runtime-app/BUILD.bazel",
        "examples/source-runtime-app/Program.cs",
        "examples/source-runtime-app/README.md",
        "examples/source-runtime-app/contract.json",
        "examples/source-runtime-app/runtime_product.bzl",
    ],
    "test_runtime_source_trials": [_UPSTREAM + "runtime_source_trials.py"],
    "test_runtime_x64": _PRODUCT + _RECIPES + _RUNTIME_COMMON + [
        "//:native_preparation_sources",
        "global.json",
        "scripts/source_runtime/native.py",
        "scripts/toolchains.json",
        _UPSTREAM + "runtime.json",
        _UPSTREAM + "runtime_contract.py",
        _UPSTREAM + "runtime_linux_outputs.json",
        _UPSTREAM + "runtime_test_documents.json",
        "tests/runtime/native_driver.py",
        "tests/runtime/native_environment.py",
    ],
    "test_winforms_layouts": ["tests/graph_build/desktop_harness.py", "tests/graph_build/winforms_layouts.py", "tests/graph_build/winforms_layout_verify.py", "tests/graph_build/winforms_source.py", "tests/graph_build/WinFormsConsumer.cs.txt"],
    "test_winforms_live_products": [
        "tests/graph_build/desktop_edits.py",
        "tests/graph_build/desktop_harness.py",
        "tests/graph_build/desktop_suites.py",
        "tests/graph_build/fixture_host.py",
        "tests/graph_build/linux_action_recovery.py",
        "tests/graph_build/winforms_edits.py",
        "tests/graph_build/WinFormsConsumer.cs.txt",
        "tests/graph_build/winforms_compare.py",
        "tests/graph_build/winforms_direct.py",
        "tests/graph_build/winforms_layouts.py",
        "tests/graph_build/winforms_layout_verify.py",
        "tests/graph_build/winforms_live_products.py",
        "tests/graph_build/winforms_inventory.py",
        "tests/graph_build/winforms_source.py",
        "tests/graph_build/winforms_suites.py",
        "tests/graph_build/upstream/winforms-live-products.json",
    ],
    "test_winforms_inventory": ["tests/graph_build/desktop_harness.py", "tests/graph_build/winforms_inventory.py", "tests/graph_build/winforms_source.py"],
    "test_winforms_source": [
        "tests/graph_build/desktop_harness.py",
        "tests/graph_build/winforms_source.py",
        "tests/graph_build/WinFormsConsumer.cs.txt",
        "//tests/desktop/packs:Directory.Build.props",
        "//tests/desktop/packs:PackMetadata.cs.txt",
        "//tests/desktop/packs:WinFormsPacks.cs.txt",
        "//tests/desktop/packs:WinFormsPacks.csproj",
    ],
    "test_wpf_consumer": [
        "tests/graph_build/WinFormsConsumer.cs.txt",
        "tests/graph_build/WpfConsumer.cs.txt",
        "tests/graph_build/desktop_edits.py",
        "tests/graph_build/desktop_harness.py",
        "tests/graph_build/fixture_host.py",
        "tests/graph_build/linux_action_recovery.py",
        "tests/graph_build/upstream/winforms-live-products.json",
        "tests/graph_build/winforms_direct.py",
        "tests/graph_build/winforms_inventory.py",
        "tests/graph_build/winforms_layout_verify.py",
        "tests/graph_build/winforms_layouts.py",
        "tests/graph_build/winforms_live_products.py",
        "tests/graph_build/winforms_source.py",
        "tests/graph_build/wpf_consumer.py",
        "tests/graph_build/wpf_edits.py",
        "//tests/desktop/packs:wpf.json",
    ],
    "test_wpf_inventory": [
        "tests/graph_build/desktop_harness.py",
        "tests/graph_build/desktop_suites.py",
        "tests/graph_build/upstream/wpf/Build.cs",
        "tests/graph_build/upstream/wpf/Runtime.cs",
        "tests/graph_build/upstream/wpf/Verify.cs",
        "tests/graph_build/wpf_suites.py",
        "tests/graph_build/wpf_inventory.py",
        "tests/graph_build/winforms_inventory.py",
        "tests/graph_build/winforms_source.py",
        "//tests/desktop/packs:Directory.Build.props",
        "//tests/desktop/packs:PackMetadata.cs.txt",
        "//tests/desktop/packs:WpfPacks.cs.txt",
        "//tests/desktop/packs:WpfPacks.csproj",
        "//tests/desktop/packs:wpf.json",
    ],
    "test_system_bwrap": ["tests/runtime/system_bwrap.py"],
}

def tooling_tests(name = "portable_tooling"):
    """Register portable unit tests in the test package."""
    for stem, data in _TESTS.items():
        dotnet_test(
            name = "tooling_" + stem,
            src = "tests/tooling/" + stem + ".py",
            data = data,
            tools = [],
            sdk = stem in ["test_graph_editor", "test_winforms_source", "test_wpf_consumer", "test_wpf_inventory"],
            unittest = True,
        )

    native.test_suite(
        name = name,
        tests = [":tooling_" + stem for stem in _TESTS],
    )
