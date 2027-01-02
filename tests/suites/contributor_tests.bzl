"""Contributor checks for the core rules."""

load("@rules_shell//shell:sh_test.bzl", "sh_test")
load(":test_support.bzl", "fixture_test")

_GRAPH = "tests/graph_build/"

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
    for target, project, inputs in [
        ("application_qualification", _GRAPH + "Applications", [".bazelversion", "examples/graph-editor/server.sh"]),
        ("cache_recovery", _GRAPH + "Cache", [".bazelversion"]),
    ]:
        fixture_test(name = target, project = project + "/" + project.split("/")[-1] + ".csproj", data = inputs)
    suites = {
        "host_tooling": [":cache_recovery"],
        "applications": [":application_qualification"],
        "sdk_contracts": [":sdk_contracts_sdk_bootstrap"],
    }
    for directory, tests in suites.items():
        native.test_suite(name = directory + "_tests", tests = tests)
    native.test_suite(name = name, tests = [":" + directory + "_tests" for directory in suites])
