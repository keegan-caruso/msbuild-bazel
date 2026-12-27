"""Offline tooling checks with a separate runfiles closure per test module."""

load("//tests/suites:test_support.bzl", "fixture_test")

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
    _GRAPH + "winforms_live_products.py",
    _UPSTREAM + "winforms-live-products.json",
]

_DESKTOP_PACK_COMMON = [
    "//tests/desktop/packs:Directory.Build.props",
    "//tests/desktop/packs:PackMetadata.cs.txt",
]

_TESTS = {
    "test_desktop_harness": _DESKTOP_HARNESS + [".bazelrc", ".bazelversion"],
    "test_fixture_cleanup": [_FIXTURE_HOST],
    "test_graph_editor": ["examples/graph-editor/export.py"],
    "test_winforms_layouts": _WINFORMS_LAYOUTS,
    "test_winforms_live_products": _WINFORMS_LIVE + [
        _GRAPH + "desktop_suites.py",
        _GRAPH + "winforms_compare.py",
        _GRAPH + "winforms_edits.py",
        _GRAPH + "winforms_suites.py",
    ],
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
    "test_wpf_inventory": _DESKTOP_HARNESS + [
        _GRAPH + "desktop_suites.py",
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
    "test_system_bwrap": ["tests/runtime/system_bwrap.py", _UPSTREAM + "runtime_product_test.py"],
}

def tooling_tests(name = "portable_tooling"):
    """Register portable unit tests in the test package."""
    for stem, data in _TESTS.items():
        fixture_test(
            name = "tooling_" + stem,
            src = "tests/tooling/" + stem + ".py",
            data = data,
            sdk = stem in ["test_graph_editor", "test_winforms_source", "test_wpf_consumer", "test_wpf_inventory"],
        )

    native.test_suite(
        name = name,
        tests = [":tooling_" + stem for stem in _TESTS] + [":runtime_host", ":runtime_measurement", ":runtime_preparation", ":runtime_qualification"],
    )
