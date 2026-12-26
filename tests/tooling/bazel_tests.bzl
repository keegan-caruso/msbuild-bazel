"""Offline tooling checks with a separate runfiles closure per test module."""

load("//tests/suites:test_support.bzl", "dotnet_test")

_GRAPH = "tests/graph_build/"
_UPSTREAM = _GRAPH + "upstream/"
_FIXTURE_HOST = _GRAPH + "fixture_host.py"

_DESKTOP_HARNESS = [
    _GRAPH + "desktop_harness.py",
    _FIXTURE_HOST,
]

_WINFORMS_SOURCE = _DESKTOP_HARNESS + [
    _GRAPH + "winforms_source.py",
]

_WINFORMS_LAYOUTS = _WINFORMS_SOURCE + [
    _GRAPH + "WinFormsConsumer.cs.txt",
    _GRAPH + "winforms_layout_verify.py",
    _GRAPH + "winforms_layouts.py",
]

_WINFORMS_LIVE = _WINFORMS_LAYOUTS + [
    _GRAPH + "desktop_edits.py",
    _GRAPH + "winforms_direct.py",
    _GRAPH + "winforms_inventory.py",
    _GRAPH + "winforms_live_products.py",
    _UPSTREAM + "winforms-live-products.json",
]

_DESKTOP_PACK_COMMON = [
    "//tests/desktop/packs:Directory.Build.props",
    "//tests/desktop/packs:PackMetadata.cs.txt",
]

_RUNTIME_COMMON = [
    "scripts/source_runtime/__init__.py",
    "scripts/source_runtime/common.py",
    "scripts/source_runtime/containers.py",
    "scripts/source_runtime/recipes.py",
    "scripts/source_runtime/state.py",
    "scripts/source_runtime/validation.py",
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
    "test_desktop_harness": _DESKTOP_HARNESS,
    "test_fixture_cleanup": [_FIXTURE_HOST],
    "test_graph_editor": ["examples/graph-editor/export.py"],
    "test_jit_handoff": [_UPSTREAM + "runtime_jit_public_consumer.py"],
    "test_native_assembly": _RUNTIME_COMMON + [
        "scripts/assemble-native-toolchain.py",
        "tests/runtime/native_environment.py",
    ],
    "test_runtime_ci_measurement": [
        _FIXTURE_HOST,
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
        _FIXTURE_HOST,
        _UPSTREAM + "runtime_demo_prepare.py",
        _UPSTREAM + "runtime_prepare.py",
    ],
    "test_runtime_product_recovery": _RUNTIME_COMMON + [
        _FIXTURE_HOST,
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
    "test_runtime_source_trials": [
        _FIXTURE_HOST,
        _UPSTREAM + "runtime_source_trials.py",
    ],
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
    "test_winforms_layouts": _WINFORMS_LAYOUTS,
    "test_winforms_live_products": _WINFORMS_LIVE + [
        _GRAPH + "desktop_suites.py",
        _GRAPH + "winforms_compare.py",
        _GRAPH + "winforms_edits.py",
        _GRAPH + "winforms_suites.py",
    ],
    "test_winforms_inventory": _WINFORMS_SOURCE + [_GRAPH + "winforms_inventory.py"],
    "test_winforms_source": _WINFORMS_SOURCE + [_GRAPH + "WinFormsConsumer.cs.txt"] + _DESKTOP_PACK_COMMON + [
        "//tests/desktop/packs:WinFormsPacks.cs.txt",
        "//tests/desktop/packs:WinFormsPacks.csproj",
    ],
    "test_wpf_consumer": _WINFORMS_LIVE + [
        _GRAPH + "WpfConsumer.cs.txt",
        _GRAPH + "wpf_consumer.py",
        _GRAPH + "wpf_edits.py",
        "//tests/desktop/packs:wpf.json",
    ],
    "test_wpf_inventory": _WINFORMS_SOURCE + [
        _GRAPH + "desktop_suites.py",
        _GRAPH + "winforms_inventory.py",
        _GRAPH + "wpf_inventory.py",
        _GRAPH + "wpf_suites.py",
        _UPSTREAM + "wpf/Build.cs",
        _UPSTREAM + "wpf/Runtime.cs",
        _UPSTREAM + "wpf/Verify.cs",
    ] + _DESKTOP_PACK_COMMON + [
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
