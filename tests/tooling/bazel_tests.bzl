"""Offline tooling checks with a separate runfiles closure per test module."""

load("//tests/suites:test_support.bzl", "fixture_test")

_GRAPH = "tests/graph_build/"
_UPSTREAM = _GRAPH + "upstream/"
_FIXTURE_HOST = _GRAPH + "fixture_host.py"

_TESTS = {
    "test_desktop_harness": [_FIXTURE_HOST, ".bazelrc", ".bazelversion"],
    "test_fixture_cleanup": [_FIXTURE_HOST],
    "test_graph_editor": ["examples/graph-editor/export.py"],
    "test_system_bwrap": ["tests/runtime/system_bwrap.py", _UPSTREAM + "runtime_product_test.py"],
}

def tooling_tests(name = "portable_tooling"):
    """Register portable unit tests in the test package.

    Args:
        name: Label of the combined test suite.
    """
    for stem, data in _TESTS.items():
        fixture_test(
            name = "tooling_" + stem,
            src = "tests/tooling/" + stem + ".py",
            data = data,
            sdk = stem == "test_graph_editor",
        )

    fixture_test(
        name = "desktop_qualification",
        project = _GRAPH + "DesktopQualification/DesktopQualification.csproj",
        data = [
            ".bazelversion",
            "global.json",
            _GRAPH + "WinFormsConsumer.cs.txt",
            _GRAPH + "WinFormsStubs.cs.txt",
            _GRAPH + "WpfConsumer.cs.txt",
            _GRAPH + "WpfStubs.cs.txt",
            _UPSTREAM + "winforms-live-products.json",
            _UPSTREAM + "wpf/Build.cs",
            _UPSTREAM + "wpf/Runtime.cs",
            _UPSTREAM + "wpf/Verify.cs",
            "//tests/desktop/packs:Directory.Build.props",
            "//tests/desktop/packs:PackMetadata.cs.txt",
            "//tests/desktop/packs:Select.cs.txt",
            "//tests/desktop/packs:WinFormsPacks.cs.txt",
            "//tests/desktop/packs:WinFormsPacks.csproj",
            "//tests/desktop/packs:WinFormsProducts.cs.txt",
            "//tests/desktop/packs:WinFormsProducts.csproj",
            "//tests/desktop/packs:WpfPacks.cs.txt",
            "//tests/desktop/packs:WpfPacks.csproj",
            "//tests/desktop/packs:wpf.json",
        ],
    )

    native.test_suite(
        name = name,
        tests = [":tooling_" + stem for stem in _TESTS] + [":desktop_qualification", ":runtime_host", ":runtime_measurement", ":runtime_preparation", ":runtime_qualification"],
    )
