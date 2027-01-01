"""Exercise public argument checks before a macro attempts to declare targets."""

load("//msbuild:defs.bzl", "msbuild_binary", "msbuild_contract", "msbuild_graph", "msbuild_library", "msbuild_sync", "msbuild_test", "msbuild_workspace")
load(":helpers.bzl", "failure_test")

def _cases():
    projects = ["App.csproj"]
    project = dict(project = "App.csproj", framework = "net11.0")
    contract = "contract.json"
    cases = {
        "contract_qualification": (msbuild_contract, dict(qualification = "membership"), "Use qualification_mode instead of qualification"),
        "graph_runner": (msbuild_graph, dict(contract = contract, runner = None), "selects the graph runner automatically"),
        "graph_sandbox_inputs": (msbuild_graph, dict(contract = contract, sandbox_inputs = False), "sandbox_inputs build flag"),
        "sync_qualification": (msbuild_sync, dict(qualification = "auto"), "Use qualification_mode instead of qualification"),
        "bad_mode": (msbuild_sync, dict(projects = projects, qualification_mode = "typo"), "qualification_mode must be"),
        "sync_membership": (msbuild_sync, dict(projects = projects, qualification_mode = "membership"), "requires a package-free C# msbuild_contract"),
        "contract_inference": (msbuild_contract, dict(group = ":group", qualification_mode = "inferred"), "requires declared sources and a locked graph"),
        "contract_mixed": (msbuild_contract, dict(group = ":group", projects = projects), "group or groups supplies projects and srcs"),
        "contract_full": (msbuild_contract, dict(group = ":group", full_sync = True, qualification_mode = "membership"), "Specify only one of full_sync or qualification_mode"),
        "membership_inputs": (msbuild_contract, dict(group = ":group", mappings = "map.json", qualification_mode = "membership"), "membership qualification does not allow mappings"),
        "locks_type": (msbuild_sync, dict(projects = projects, package_locks = ":lock"), "package_locks must be a list"),
        "missing_srcs": (msbuild_contract, dict(projects = projects), "msbuild_contract requires a complete srcs workspace snapshot"),
        "binary_library": (msbuild_binary, project | dict(output_type = "Library"), "msbuild_binary requires output_type Exe or WinExe"),
        "mtp_library": (msbuild_test, project | dict(test_protocol = "mtp", output_type = "Library"), "Library for vstest"),
    }
    for option, macro, value, attrs in [
        ("qualification_mode", msbuild_sync, "full", dict(projects = projects)),
        ("package_locks", msbuild_sync, [], dict(projects = projects)),
        ("cache_restore", msbuild_graph, False, dict(contract = contract)),
        ("deps", msbuild_library, [], project),
        ("tests", msbuild_workspace, {}, dict(apps = {"app": "App.csproj"})),
    ]:
        attrs[option] = select({"//conditions:default": value})
        cases["select_" + option] = (macro, attrs, option + " must be known during macro expansion and cannot use select()")
    for option in ["entry_projects", "project_inputs", "restore"]:
        cases[option] = (msbuild_graph, {"contract": contract, option: None}, "msbuild_graph does not accept " + option)
    for option in ["qualification_cache", "seed_build_cache", "contract_only", "package_build", "resolve_references", "infer_references", "compile_membership"]:
        for flag in [True, False]:
            cases[option + "_" + str(flag)] = (msbuild_sync, {"projects": projects, option: flag}, option + " was retired")
    for case, attrs, message in [
        ("project", dict(project = "App.csproj"), "does not accept project"),
        ("library", dict(library = True), "does not accept library"),
        ("tests_list", dict(tests = ["Tests.csproj"]), "tests must be a dictionary"),
        ("duplicate_project", dict(apps = {"a": "One.csproj"}, libraries = {"b": "One.csproj"}), "distinct workspace entry projects"),
        ("test_options", dict(tests = {"unit": "Unit.csproj"}, test_options = {"unit": {}}), "Unknown test project in test_options: unit"),
    ]:
        cases["workspace_" + case] = (msbuild_workspace, attrs, message)
    for target, attrs in [
        ("a", dict(apps = {"a": "One.csproj"}, tests = {"a": "Two.csproj"})),
        ("a_publish", dict(apps = {"a": "One.csproj", "a_publish": "Two.csproj"})),
        ("tests", dict(tests = {"tests": "One.csproj", "b": "Two.csproj"})),
        ("sync", dict(libraries = {"sync": "One.csproj"})),
        ("graph_sources", dict(libraries = {"graph_sources": "One.csproj"})),
        ("publish_graph_sources", dict(apps = {"publish_graph_sources": "One.csproj"})),
        ("graph_partition_restore", dict(apps = {"graph_partition_restore": "One.csproj"})),
        ("graph__contracts", dict(tests = {"graph__contracts": "One.csproj"})),
        ("graph__pinned__restore", dict(apps = {"graph__pinned__restore": "One.csproj"})),
        ("graph__projects/0", dict(libraries = {"graph__projects/0": "One.csproj"})),
        ("probe", dict(apps = {"probe": "One.csproj"})),
    ]:
        cases["workspace_conflict_" + target.replace("/", "_")] = (msbuild_workspace, attrs, "Conflicting msbuild_workspace target: " + target)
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
