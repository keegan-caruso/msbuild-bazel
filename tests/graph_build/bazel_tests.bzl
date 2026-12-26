"""Direct graph controls that run without launching a second Bazel server."""

load("//tests/suites:test_support.bzl", "dotnet_test")

_DIR = "tests/graph_build/"
_GRAPH = ["GraphBuild"]
_SYNC = _GRAPH + ["ProjectSync"]

_TOOLS = {
    "analyzers": _SYNC,
    "compiler_references": _SYNC,
    "configurations": _GRAPH,
    "consumer_references": _SYNC,
    "design_time": _GRAPH,
    "entry_properties": _SYNC,
    "input_directories": _SYNC,
    "input_integrity": _GRAPH,
    "managed_inputs": _SYNC,
    "output_files": _SYNC,
    "output_ownership": _SYNC,
    "packages": _GRAPH,
    "packaging_outputs": _SYNC + ["ArtifactTools"],
    "prepared_restore": _GRAPH,
    "private_assets": _GRAPH,
    "qualify": _GRAPH,
    "runfiles": ["ProjectSync", "ArtifactTools"],
    "sandbox_inputs": _GRAPH,
    "temporary_outputs": _SYNC,
}

_RAW_GRAPH = [
    _DIR + "upstream/RuntimeRawGraph.cs.txt",
    _DIR + "upstream/RuntimeRawGraph.csproj.txt",
]

_DATA = {
    "design_time": [_DIR + "fixture_host.py"],
    "entry_properties": _RAW_GRAPH,
    "input_integrity": ["//tools/GraphBuild:sources"],
    "managed_inputs": _RAW_GRAPH + [
        "tests/runtime/Inventory.csproj.txt",
        "tests/runtime/RawTimingLog.cs.txt",
    ],
    "output_ownership": [
        _DIR + "OutputOwnership.cs.txt",
        "//tools/GraphBuild:sources",
    ],
    "runfiles": [
        _DIR + "Runfiles.cs.txt",
        "//tools:RelativePathComponents.cs",
        "//tools:Runfiles.cs",
    ],
}

def graph_tests(name = "graph_controls"):
    """Register each direct probe and a suite in the test package.

    Args:
        name: Name of the suite containing the individual graph tests.
    """
    tests = []
    for stem, case in {
        "initial_targets": "GraphInitialTargets",
        "invalidation": "GraphInvalidation",
        "profiling": "GraphProfiling",
        "reference_roles": "GraphReferenceRoles",
        "replay": "GraphReplay",
        "reviewed_dependencies": "GraphReviewedDependencies",
        "resource_state": "GraphResourceState",
        "signing": "GraphSigning",
        "source_groups": "GraphSourceGroups",
        "web": "GraphWeb",
    }.items():
        native.test_suite(name = "graph_" + stem, tests = [":managed_" + case])
        tests.append(":graph_" + stem)
    for stem, tools in _TOOLS.items():
        target = "graph_" + stem
        helpers = [] if stem == "qualify" else [_DIR + "qualify.py"]
        dotnet_test(
            name = target,
            src = _DIR + stem + ".py",
            data = helpers + _DATA.get(stem, []),
            tools = tools,
        )
        tests.append(":" + target)
    native.test_suite(name = name, tests = tests)
