"""Offline tooling checks with a separate runfiles closure per test module."""

load("//tests/suites:test_support.bzl", "fixture_test")

_GRAPH = "tests/graph_build/"
_UPSTREAM = _GRAPH + "upstream/"

def tooling_tests(name = "portable_tooling"):
    """Register portable unit tests in the test package.

    Args:
        name: Label of the combined test suite.
    """
    fixture_test(
        name = "tooling_test_desktop_harness",
        src = "tests/tooling/test_desktop_harness.py",
        data = [_GRAPH + "fixture_host.py", ".bazelrc", ".bazelversion"],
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
        tests = [
            ":application_qualification",
            ":desktop_qualification",
            ":runtime_host",
            ":runtime_measurement",
            ":runtime_preparation",
            ":runtime_qualification",
            ":tooling_test_desktop_harness",
        ],
    )
