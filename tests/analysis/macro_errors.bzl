"""Exercise public argument checks before a macro attempts to declare targets."""

load("//msbuild:defs.bzl", "msbuild_contract", "msbuild_graph", "msbuild_sync", "msbuild_workspace")
load(":helpers.bzl", "failure_test")

def _cases():
    projects = ["App.csproj"]
    contract = "contract.json"
    cases = {
        "contract_qualification": (msbuild_contract, dict(qualification = "membership"), "selects qualification automatically"),
        "graph_runner": (msbuild_graph, dict(contract = contract, runner = None), "selects the graph runner automatically"),
        "graph_sandbox_inputs": (msbuild_graph, dict(contract = contract, sandbox_inputs = False), "sandbox_inputs build flag"),
        "sync_qualification": (msbuild_sync, dict(qualification = "auto"), "selects qualification automatically"),
        "missing_srcs": (msbuild_contract, dict(projects = projects), "msbuild_contract requires a complete srcs workspace snapshot"),
    }
    for option, macro, value, attrs in [
        ("cache_restore", msbuild_graph, False, dict(contract = contract)),
        ("tests", msbuild_workspace, [], dict(project = "App.csproj")),
    ]:
        attrs[option] = select({"//conditions:default": value})
        cases["select_" + option] = (macro, attrs, option + " must be known during macro expansion and cannot use select()")
    for option in ["entry_projects", "project_inputs", "restore"]:
        cases[option] = (msbuild_graph, {"contract": contract, option: None}, "msbuild_graph does not accept " + option)
    for option in ["qualification_cache", "seed_build_cache", "contract_only", "package_build", "resolve_references", "infer_references", "compile_membership"]:
        for flag in [True, False]:
            cases[option + "_" + str(flag)] = (msbuild_sync, {"projects": projects, option: flag}, option + " was retired")
    return cases

_CASES = _cases()

def _invalid_impl(ctx):
    # Run the macro inside analysis so failure_test can capture its diagnostic.
    macro, attrs, _ = _CASES[ctx.attr.case]
    macro(name = "probe", **attrs)
    fail("Expected macro to reject " + ctx.attr.case)

_invalid = rule(
    implementation = _invalid_impl,
    attrs = {"case": attr.string(mandatory = True)},
)

def macro_error_tests(name):
    """Register one diagnostic check per invalid argument.

    Args:
        name: Aggregate test suite and target prefix.
    """
    tests = []
    for case, (_, _, message) in _CASES.items():
        label = name + "_" + case
        _invalid(name = label + "_invalid", case = case, tags = ["manual"])
        failure_test(label, ":" + label + "_invalid", message)
        tests.append(":" + label)
    native.test_suite(name = name, tests = tests, visibility = ["//tests/integration:__pkg__"])
