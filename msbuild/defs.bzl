"""Public API for declared MSBuild graphs, artifacts and executable tests."""

load("//msbuild:graph.bzl", _msbuild_graph = "msbuild_graph", _msbuild_graph_binary = "msbuild_graph_binary", _msbuild_graph_layout = "msbuild_graph_layout", _msbuild_graph_layouts = "msbuild_graph_layouts", _msbuild_graph_output = "msbuild_graph_output", _msbuild_graph_restore = "msbuild_graph_restore", _msbuild_graph_runner = "msbuild_graph_runner", _msbuild_graph_test = "msbuild_graph_test")
load("//msbuild:groups.bzl", _msbuild_group_contract = "msbuild_group_contract", _msbuild_project_group = "msbuild_project_group")
load("//msbuild:sync.bzl", _msbuild_explain = "msbuild_explain", _msbuild_nuget_update = "msbuild_nuget_update", _msbuild_profile = "msbuild_profile", _msbuild_sync = "msbuild_sync", _msbuild_update = "msbuild_update")
load("//msbuild/private:inputs.bzl", _msbuild_file_binding = "msbuild_file_binding", _msbuild_tool = "msbuild_tool")
load("//msbuild/private:layouts.bzl", _msbuild_layout = "msbuild_layout", _msbuild_native_tool = "msbuild_native_tool", _msbuild_runtime = "msbuild_runtime")
load("//msbuild/private:macro.bzl", "require_static")
load("//msbuild/private:native_toolchain.bzl", _msbuild_native_toolchain = "msbuild_native_toolchain", _msbuild_native_toolchain_archive = "msbuild_native_toolchain_archive", _msbuild_native_toolchain_packages = "msbuild_native_toolchain_packages")
load("//msbuild/private:packages.bzl", _msbuild_generated_nuget_package = "msbuild_generated_nuget_package", _msbuild_nuget_dependencies = "msbuild_nuget_dependencies", _msbuild_nuget_package = "msbuild_nuget_package", _msbuild_package_lock = "msbuild_package_lock")
load("//msbuild/private:product.bzl", _MSBuildProductInfo = "MSBuildProductInfo")
load("//msbuild/private:providers.bzl", _MSBuildBindingInfo = "MSBuildBindingInfo", _MSBuildLayoutInfo = "MSBuildLayoutInfo", _MSBuildPackageInfo = "MSBuildPackageInfo", _MSBuildPackageLockInfo = "MSBuildPackageLockInfo", _MSBuildRuntimeInfo = "MSBuildRuntimeInfo", _MSBuildTestToolInfo = "MSBuildTestToolInfo", _MSBuildToolInfo = "MSBuildToolInfo")
load("//msbuild/private:runtime_layout.bzl", _msbuild_runtime_layout = "msbuild_runtime_layout")
load("//msbuild/private:test_tools.bzl", _msbuild_test_tool = "msbuild_test_tool")

MSBuildProductInfo = _MSBuildProductInfo
MSBuildBindingInfo = _MSBuildBindingInfo
MSBuildLayoutInfo = _MSBuildLayoutInfo
MSBuildPackageInfo = _MSBuildPackageInfo
MSBuildPackageLockInfo = _MSBuildPackageLockInfo
MSBuildRuntimeInfo = _MSBuildRuntimeInfo
MSBuildTestToolInfo = _MSBuildTestToolInfo
MSBuildToolInfo = _MSBuildToolInfo
msbuild_file_binding = _msbuild_file_binding
msbuild_generated_nuget_package = _msbuild_generated_nuget_package
msbuild_layout = _msbuild_layout
msbuild_native_tool = _msbuild_native_tool
msbuild_native_toolchain = _msbuild_native_toolchain
msbuild_native_toolchain_archive = _msbuild_native_toolchain_archive
msbuild_native_toolchain_packages = _msbuild_native_toolchain_packages
msbuild_nuget_dependencies = _msbuild_nuget_dependencies
msbuild_nuget_package = _msbuild_nuget_package
msbuild_package_lock = _msbuild_package_lock
msbuild_runtime = _msbuild_runtime
msbuild_runtime_layout = _msbuild_runtime_layout
msbuild_test_tool = _msbuild_test_tool
msbuild_tool = _msbuild_tool

msbuild_group_contract = _msbuild_group_contract
msbuild_project_group = _msbuild_project_group
msbuild_graph = _msbuild_graph
msbuild_graph_restore = _msbuild_graph_restore
msbuild_graph_runner = _msbuild_graph_runner

def msbuild_graph_test(name, native_runfiles = None, **kwargs):
    """Run a graph test, automatically using qualified read-only runfiles."""
    _msbuild_graph_test(name = name, native_runfiles = native_runfiles, automatic_runfiles = native_runfiles == None, **kwargs)

def msbuild_graph_binary(name, native_runfiles = None, **kwargs):
    """Launch a graph application, automatically using qualified read-only runfiles."""
    _msbuild_graph_binary(name = name, native_runfiles = native_runfiles, automatic_runfiles = native_runfiles == None, **kwargs)

msbuild_graph_layout = _msbuild_graph_layout
msbuild_graph_layouts = _msbuild_graph_layouts

msbuild_graph_output = _msbuild_graph_output

def _project_test(name, project, options):
    require_static(test_options = options.get(project))
    kwargs = dict(options.get(project, {}))
    require_static(test_protocol = kwargs.get("test_protocol"), test_runner = kwargs.get("test_runner"))
    if kwargs.get("test_protocol") == "vstest" and not kwargs.get("test_runner"):
        kwargs.setdefault("test_sdk_runner", True)
    msbuild_graph_test(name = name, graph = ":graph", project = project, **kwargs)

def _declare_workspace_common(name, projects, graph, test_projects, mappings, package_lock, test_options, publish, caller):
    require_static(graph = graph, package_lock = package_lock, test_options = test_options)
    if native.package_name():
        fail("%s must be called from the workspace root" % caller)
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
    _msbuild_profile(name = "profile", target = "//:" + name, tags = ["manual"])
    if publish:
        graph(name = "publish_graph", target = "Publish", runner = ":graph_runner")
    return True

def msbuild_app(name, project, graph = None, tests = [], library = False, mappings = None, package_lock = None, test_options = {}):
    """Declare a workspace's sync, application, executable tests and publish layout.

    Args:
        name: Application target name.
        project: Main project path, relative to the workspace root.
        graph: Generated app_graph function. Omit only for the first sync.
        tests: Test project paths.
        library: Export a library layout instead of a runnable application.
        test_options: Test project path to msbuild_graph_test keyword arguments.
        package_lock: Default archive inventory, also enables update_packages.
        mappings: Optional reviewed ProjectSync mappings, including compileGlobs.
    """
    require_static(project = project, tests = tests, library = library)
    if type(tests) != "list":
        fail("msbuild_app tests must be a list of project paths")
    if project in tests or len({path: True for path in tests}) != len(tests):
        fail("msbuild_app needs distinct application and test projects")
    if not _declare_workspace_common(name, [project] + tests, graph, tests, mappings, package_lock, test_options, True, "msbuild_app"):
        return
    if library:
        msbuild_graph_layout(name = name, graph = ":graph", project = project)
    else:
        msbuild_graph_binary(name = name, graph = ":graph", project = project)
    if len(tests) == 1:
        _project_test("tests", tests[0], test_options)
    elif tests:
        targets = []
        for index, test in enumerate(tests):
            target = "tests_" + str(index + 1)
            _project_test(target, test, test_options)
            targets.append(":" + target)
        native.test_suite(name = "tests", tests = targets)
    msbuild_graph_layout(name = "publish", graph = ":publish_graph", project = project)

def msbuild_workspace(name, graph, apps = {}, libraries = {}, tests = {}, mappings = None, package_lock = None, test_options = {}):
    """Share one configured Build graph between named entry points.

    Args:
        name: Aggregate build target.
        graph: Generated app_graph function.
        apps: Binary label names mapped to project paths.
        libraries: Layout label names mapped to project paths.
        tests: Test label names mapped to project paths.
        mappings: Optional ProjectSync mappings.
        test_options: Test project path to msbuild_graph_test keyword arguments.
        package_lock: Default NuGet inventory.
    """
    require_static(apps = apps, libraries = libraries, tests = tests)
    if any([type(targets) != "dict" for targets in [apps, libraries, tests]]):
        fail("msbuild_workspace apps, libraries and tests must map names to project paths")
    projects = apps.values() + libraries.values() + tests.values()
    if not projects or len({path: True for path in projects}) != len(projects):
        fail("Expected distinct workspace entry projects")
    if not _declare_workspace_common(name, projects, graph, tests.values(), mappings, package_lock, test_options, bool(apps), "msbuild_workspace"):
        return
    native.alias(name = name, actual = ":graph")
    for target, project in apps.items():
        msbuild_graph_binary(name = target, graph = ":graph", project = project)
        msbuild_graph_layout(name = target + "_publish", graph = ":publish_graph", project = project)
    for target, project in libraries.items():
        msbuild_graph_layout(name = target, graph = ":graph", project = project)
    if "tests" in tests and len(tests) > 1:
        fail("msbuild_workspace reserves target name 'tests' for the aggregate test_suite when multiple test projects are declared")
    for target, project in tests.items():
        _project_test(target, project, test_options)
    if tests and "tests" not in tests:
        native.test_suite(name = "tests", tests = [":" + target for target in tests])
