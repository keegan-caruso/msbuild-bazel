"""ProjectSync and ArtifactTools unit suites in the test package."""

load("//tests/suites:test_support.bzl", "dotnet_test")

def unit_tests(name = "unit_tests"):
    """Declare one test target per unittest module and a suite for both tools.

    Args:
        name: The label name for the combined suite.
    """
    tests = []
    for directory, stem, tools, data in [
        ("artifact_tools", "test_artifacts", ["ArtifactTools"], []),
        ("artifact_tools", "test_coverage", ["ArtifactTools"], []),
        ("project_sync", "test_case_names", [], ["tests/runtime/case_names.py"]),
        ("project_sync", "test_input_observations", [], [
            "//tools/GraphBuild:sources",
            "//tools/ProjectSync:sources",
        ]),
        ("project_sync", "test_nuget_update", ["ProjectSync"], []),
        ("project_sync", "test_partitions", ["ProjectSync"], [
            "tests/graph_build/partition_profile.py",
            "tests/project_sync/test_sync.py",
        ]),
        ("project_sync", "test_sync", ["ProjectSync", "GraphBuild"], ["tests/graph_build/fixture_host.py"]),
    ]:
        target = "unit_" + stem
        dotnet_test(
            name = target,
            src = "tests/%s/%s.py" % (directory, stem),
            data = data,
            tools = tools,
            unittest = True,
        )
        tests.append(":" + target)
    native.test_suite(
        name = name,
        tests = tests,
    )
