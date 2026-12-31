"""Public API for declared MSBuild graphs, artifacts and executable tests."""

load("//msbuild:graph.bzl", _MSBuildGraphInfo = "MSBuildGraphInfo", _MSBuildGraphRestoreInfo = "MSBuildGraphRestoreInfo", _msbuild_graph = "msbuild_graph", _msbuild_graph_binary = "msbuild_graph_binary", _msbuild_graph_layout = "msbuild_graph_layout", _msbuild_graph_output = "msbuild_graph_output", _msbuild_graph_restore = "msbuild_graph_restore", _msbuild_graph_test = "msbuild_graph_test")
load("//msbuild:groups.bzl", _msbuild_project_group = "msbuild_project_group")
load("//msbuild:native_tools.bzl", _msbuild_native_tools = "msbuild_native_tools")
load("//msbuild:sdk.bzl", _msbuild_sdk = "msbuild_sdk")
load("//msbuild:sync.bzl", _msbuild_explain = "msbuild_explain", _msbuild_init = "msbuild_init", _msbuild_nuget_update = "msbuild_nuget_update", _msbuild_sync = "msbuild_sync", _msbuild_update = "msbuild_update")
load("//msbuild/private:inputs.bzl", _msbuild_tool = "msbuild_tool")
load("//msbuild/private:layouts.bzl", _msbuild_layout = "msbuild_layout", _msbuild_runtime = "msbuild_runtime")
load("//msbuild/private:macro.bzl", "require_static")
load("//msbuild/private:packages.bzl", _msbuild_nuget_package = "msbuild_nuget_package", _msbuild_package_lock = "msbuild_package_lock")
load("//msbuild/private:product.bzl", _MSBuildProductInfo = "MSBuildProductInfo")
load("//msbuild/private:providers.bzl", _MSBuildBindingInfo = "MSBuildBindingInfo", _MSBuildLayoutInfo = "MSBuildLayoutInfo", _MSBuildPackageInfo = "MSBuildPackageInfo", _MSBuildPackageLockInfo = "MSBuildPackageLockInfo", _MSBuildRuntimeInfo = "MSBuildRuntimeInfo")
load("//msbuild/private:runtime_layout.bzl", _msbuild_runtime_layout = "msbuild_runtime_layout")

MSBuildGraphInfo = _MSBuildGraphInfo
MSBuildGraphRestoreInfo = _MSBuildGraphRestoreInfo
MSBuildProductInfo = _MSBuildProductInfo
MSBuildBindingInfo = _MSBuildBindingInfo
MSBuildLayoutInfo = _MSBuildLayoutInfo
MSBuildPackageInfo = _MSBuildPackageInfo
MSBuildPackageLockInfo = _MSBuildPackageLockInfo
MSBuildRuntimeInfo = _MSBuildRuntimeInfo
msbuild_explain = _msbuild_explain
msbuild_init = _msbuild_init
msbuild_layout = _msbuild_layout
msbuild_native_tools = _msbuild_native_tools
msbuild_nuget_package = _msbuild_nuget_package
msbuild_nuget_update = _msbuild_nuget_update
msbuild_package_lock = _msbuild_package_lock
msbuild_runtime = _msbuild_runtime
msbuild_runtime_layout = _msbuild_runtime_layout
msbuild_sdk = _msbuild_sdk
msbuild_sync = _msbuild_sync
msbuild_tool = _msbuild_tool
msbuild_update = _msbuild_update

msbuild_project_group = _msbuild_project_group
msbuild_graph = _msbuild_graph
msbuild_graph_restore = _msbuild_graph_restore

msbuild_graph_test = _msbuild_graph_test
msbuild_graph_binary = _msbuild_graph_binary
msbuild_graph_layout = _msbuild_graph_layout

msbuild_graph_output = _msbuild_graph_output

def _project_test(name, project, options):
    require_static(test_options = options.get(project))
    kwargs = dict(options.get(project, {}))
    require_static(test_protocol = kwargs.get("test_protocol"), test_runner = kwargs.get("test_runner"))
    if kwargs.get("test_protocol") == "vstest" and not kwargs.get("test_runner"):
        kwargs.setdefault("test_sdk_runner", True)
    msbuild_graph_test(name = name, graph = ":graph", project = project, **kwargs)

def _declare_workspace_common(name, projects, graph, test_projects, mappings, package_lock, test_options, publish):
    require_static(graph = graph, package_lock = package_lock, test_options = test_options)
    if native.package_name():
        fail("msbuild_workspace must be called from the workspace root")
    for path in test_options:
        if path not in test_projects:
            fail("Unknown test project in test_options: " + path)
    if package_lock:
        _msbuild_nuget_update(name = "update_packages", projects = projects, mappings = mappings)
    _msbuild_sync(name = "sync", projects = projects, mappings = mappings, package_lock = package_lock)
    _msbuild_update(name = "update", packages = bool(package_lock), tags = ["manual"])
    if graph == None:
        return False
    graph(name = "graph")
    _msbuild_explain(name = "explain", target = "//:" + name, tags = ["manual"])
    if publish:
        graph(name = "publish_graph", target = "Publish", runner = ":graph_runner")
    return True

def msbuild_workspace(name, graph = None, project = None, library = False, apps = {}, libraries = {}, tests = None, mappings = None, package_lock = None, test_options = {}):
    """Declare a workspace's sync, build, run, publish and test targets.

    Use `project` (with optional `library = True` and `tests = [...]`) for a
    single-project workspace, or `apps`/`libraries`/`tests` dicts to share one
    graph across multiple named entry points.

    Args:
        name: Main application/library target name (single-project) or aggregate build target (multi-project).
        graph: Generated app_graph function. Omit only for the first sync.
        project: Single main project path, relative to the workspace root.
        library: With `project`, export a library layout instead of a runnable application.
        apps: Multi-project binary label names mapped to project paths.
        libraries: Multi-project layout label names mapped to project paths.
        tests: List of test project paths (with `project`) or dict of test labels to project paths.
        mappings: Optional reviewed ProjectSync mappings, including compileGlobs.
        package_lock: Default archive inventory, also enables update_packages.
        test_options: Test project path to msbuild_graph_test keyword arguments.
    """
    require_static(project = project, library = library, apps = apps, libraries = libraries, tests = tests)
    if project != None:
        if apps or libraries:
            fail("msbuild_workspace cannot combine project with apps or libraries")
        test_list = [] if tests == None else tests
        if type(test_list) != "list":
            fail("msbuild_workspace with project requires tests to be a list of project paths")
        if project in test_list or len({path: True for path in test_list}) != len(test_list):
            fail("msbuild_workspace needs distinct application and test projects")
        if not _declare_workspace_common(name, [project] + test_list, graph, test_list, mappings, package_lock, test_options, True):
            return
        if library:
            msbuild_graph_layout(name = name, graph = ":graph", project = project)
        else:
            msbuild_graph_binary(name = name, graph = ":graph", project = project)
        if len(test_list) == 1:
            _project_test("tests", test_list[0], test_options)
        elif test_list:
            targets = []
            for index, test in enumerate(test_list):
                target = "tests_" + str(index + 1)
                _project_test(target, test, test_options)
                targets.append(":" + target)
            native.test_suite(name = "tests", tests = targets)
        msbuild_graph_layout(name = "publish", graph = ":publish_graph", project = project)
        return

    if library:
        fail("msbuild_workspace library = True requires project")
    test_dict = {} if tests == None else tests
    if any([type(targets) != "dict" for targets in [apps, libraries, test_dict]]):
        fail("msbuild_workspace apps, libraries and tests must map names to project paths")
    projects = apps.values() + libraries.values() + test_dict.values()
    if not projects or len({path: True for path in projects}) != len(projects):
        fail("Expected distinct workspace entry projects")
    if not _declare_workspace_common(name, projects, graph, test_dict.values(), mappings, package_lock, test_options, bool(apps)):
        return
    native.alias(name = name, actual = ":graph")
    for target, path in apps.items():
        msbuild_graph_binary(name = target, graph = ":graph", project = path)
        msbuild_graph_layout(name = target + "_publish", graph = ":publish_graph", project = path)
    for target, path in libraries.items():
        msbuild_graph_layout(name = target, graph = ":graph", project = path)
    if "tests" in test_dict and len(test_dict) > 1:
        fail("msbuild_workspace reserves target name 'tests' for the aggregate test_suite when multiple test projects are declared")
    for target, path in test_dict.items():
        _project_test(target, path, test_options)
    if test_dict and "tests" not in test_dict:
        native.test_suite(name = "tests", tests = [":" + target for target in test_dict])
