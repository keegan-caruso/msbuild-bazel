"""Offline tooling checks with a separate runfiles closure per test module."""

load("//tests/suites:test_support.bzl", "fixture_test", "python_fixture_test")

_GRAPH = "tests/graph_build/"
_UPSTREAM = _GRAPH + "upstream/"

def tooling_tests(name = "portable_tooling"):
    """Register portable unit tests in the test package.

    Args:
        name: Label of the combined test suite.
    """
    python_fixture_test(
        name = "tooling_test_desktop_harness",
        src = "tests/tooling/test_desktop_harness.py",
        data = [_GRAPH + "fixture_host.py", ".bazelrc", ".bazelversion"],
    )

    consumers = ["WinFormsConsumer", "WinFormsStubs", "WpfConsumer", "WpfStubs"]
    packs = ["Directory.Build.props", "PackMetadata.cs.txt", "Select.cs.txt", "wpf.json"]
    for project in ["WinFormsPacks", "WinFormsProducts", "WpfPacks"]:
        packs.extend([project + ".cs.txt", project + ".csproj"])
    desktop = [".bazelversion", "global.json"] + [_GRAPH + file + ".cs.txt" for file in consumers]
    desktop.extend([_UPSTREAM + file for file in ["winforms-live-products.json", "wpf/native.json", "wpf/Build.cs", "wpf/Runtime.cs", "wpf/Verify.cs"]])
    desktop.append("//tests/support:Harness.cs")
    desktop.extend(["//tests/desktop/packs:" + file for file in packs])
    fixture_test(name = "desktop_qualification", project = _GRAPH + "DesktopQualification/DesktopQualification.csproj", data = desktop)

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
