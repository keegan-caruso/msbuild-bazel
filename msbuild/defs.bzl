"""Public API for declared MSBuild graphs, artifacts and executable tests."""

load("//msbuild:graph.bzl", _MSBuildGraphInfo = "MSBuildGraphInfo", _msbuild_graph = "msbuild_graph", _msbuild_graph_binary = "msbuild_graph_binary", _msbuild_graph_layout = "msbuild_graph_layout", _msbuild_graph_output = "msbuild_graph_output", _msbuild_graph_test = "msbuild_graph_test")
load("//msbuild:groups.bzl", _msbuild_project_group = "msbuild_project_group")
load("//msbuild:native_tools.bzl", _msbuild_native_tools = "msbuild_native_tools")
load("//msbuild:sdk.bzl", _msbuild_sdk = "msbuild_sdk")
load("//msbuild:sync.bzl", _msbuild_contract = "msbuild_contract", _msbuild_explain = "msbuild_explain", _msbuild_init = "msbuild_init", _msbuild_inspect = "msbuild_inspect", _msbuild_nuget_update = "msbuild_nuget_update", _msbuild_sync = "msbuild_sync", _msbuild_update = "msbuild_update")
load("//msbuild/private:inputs.bzl", _msbuild_tool = "msbuild_tool")
load("//msbuild/private:layouts.bzl", _msbuild_layout = "msbuild_layout", _msbuild_runtime = "msbuild_runtime")
load("//msbuild/private:macro.bzl", "require_static")
load("//msbuild/private:packages.bzl", _msbuild_nuget_package = "msbuild_nuget_package", _msbuild_package_lock = "msbuild_package_lock")
load("//msbuild/private:product.bzl", _MSBuildProductInfo = "MSBuildProductInfo")
load("//msbuild/private:providers.bzl", _MSBuildBindingInfo = "MSBuildBindingInfo", _MSBuildLayoutInfo = "MSBuildLayoutInfo", _MSBuildPackageInfo = "MSBuildPackageInfo", _MSBuildPackageLockInfo = "MSBuildPackageLockInfo", _MSBuildRuntimeInfo = "MSBuildRuntimeInfo")
load("//msbuild/private:runtime_layout.bzl", _msbuild_runtime_layout = "msbuild_runtime_layout")

MSBuildGraphInfo = _MSBuildGraphInfo
MSBuildProductInfo = _MSBuildProductInfo
MSBuildBindingInfo = _MSBuildBindingInfo
MSBuildLayoutInfo = _MSBuildLayoutInfo
MSBuildPackageInfo = _MSBuildPackageInfo
MSBuildPackageLockInfo = _MSBuildPackageLockInfo
MSBuildRuntimeInfo = _MSBuildRuntimeInfo
msbuild_contract = _msbuild_contract
msbuild_explain = _msbuild_explain
msbuild_init = _msbuild_init
msbuild_inspect = _msbuild_inspect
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

msbuild_graph_test = _msbuild_graph_test
msbuild_graph_binary = _msbuild_graph_binary
msbuild_graph_layout = _msbuild_graph_layout

msbuild_graph_output = _msbuild_graph_output

def _workspace_projects(name, apps, libraries, tests):
    targets = ["sync", "update", "upgrade", "update_packages", "graph", "graph_runner", "graph_restore", "graph_sources", "graph_partition_restore", "explain", name]
    if apps:
        targets.extend(["publish_graph", "publish_graph_runner", "publish_graph_restore", "publish_graph_sources"])
    projects = []
    for kind, entries in [("apps", apps), ("libraries", libraries), ("tests", tests)]:
        if type(entries) != "dict":
            fail("msbuild_workspace %s must be a dictionary mapping target names to project paths" % kind)
        for target, path in entries.items():
            if type(target) != "string" or not target or type(path) != "string" or not path:
                fail("msbuild_workspace %s requires nonempty target names and project paths" % kind)
            projects.append(path)
            targets.append(target)
            if kind == "apps":
                targets.append(target + "_publish")
    if not projects or len({path: True for path in projects}) != len(projects):
        fail("Expected distinct workspace entry projects")
    if tests and (len(tests) > 1 or "tests" not in tests):
        targets.append("tests")
    seen = {}

    # Automatic partitions declare graph__contracts, graph__projects/<index>
    # and graph__<group> targets, including user-pinned group names.
    for target in targets:
        if target in seen or target.startswith("graph__"):
            fail("Conflicting msbuild_workspace target: " + target)
        seen[target] = True
    return projects

def msbuild_workspace(name, graph = None, *, apps = {}, libraries = {}, tests = {}, entry = None, mappings = None, package_lock = None, test_options = {}, **kwargs):
    """Declare a workspace's sync, build, run, publish and test targets.

    Args:
        name: Aggregate build target name.
        graph: Generated app_graph function. Omit only for the first sync.
        apps: Binary target names mapped to project paths. Each also gets a _publish layout.
        libraries: Layout target names mapped to project paths.
        tests: Test target names mapped to project paths. Run all with //:tests.
        entry: Optional solution or Traversal project used as the sole Sync and NuGet entry.
        mappings: Optional reviewed ProjectSync mappings, including compileGlobs.
        package_lock: Default archive inventory, also enables update_packages.
        test_options: Test project path to msbuild_graph_test keyword arguments.
        **kwargs: Unsupported arguments, diagnosed for migration.
    """
    if kwargs:
        fail("msbuild_workspace does not accept %s. Use apps, libraries and tests dictionaries." % ", ".join(kwargs.keys()))
    require_static(apps = apps, libraries = libraries, tests = tests, entry = entry, graph = graph, package_lock = package_lock, test_options = test_options)
    projects = _workspace_projects(name, apps, libraries, tests)
    if entry != None:
        if type(entry) != "string" or not entry.lower().endswith((".proj", ".sln", ".slnx")):
            fail("msbuild_workspace entry must be a Traversal project (.proj) or solution (.sln or .slnx)")
        projects = [entry]
    if type(test_options) != "dict":
        fail("msbuild_workspace test_options must map test project paths to dictionaries")
    test_projects = {path: True for path in tests.values()}
    for path, options in test_options.items():
        require_static(test_options = options)
        if type(path) != "string" or type(options) != "dict":
            fail("msbuild_workspace test_options must map test project paths to dictionaries")
        if path not in test_projects:
            fail("Unknown test project in test_options: " + path)
    if native.package_name():
        fail("msbuild_workspace must be called from the workspace root")
    if package_lock:
        _msbuild_nuget_update(name = "update_packages", projects = projects, mappings = mappings)
    _msbuild_sync(name = "sync", projects = projects, mappings = mappings, package_lock = package_lock)
    _msbuild_update(name = "update", packages = bool(package_lock), tags = ["manual"])
    if graph == None:
        return
    graph(name = "graph")
    native.alias(name = name, actual = ":graph")
    _msbuild_explain(name = "explain", target = "//:" + name, tags = ["manual"])
    if apps:
        graph(name = "publish_graph", target = "Publish")
    for target, path in apps.items():
        msbuild_graph_binary(name = target, graph = ":graph", project = path)
        msbuild_graph_layout(name = target + "_publish", graph = ":publish_graph", project = path)
    for target, path in libraries.items():
        msbuild_graph_layout(name = target, graph = ":graph", project = path)
    for target, path in tests.items():
        msbuild_graph_test(name = target, graph = ":graph", project = path, **test_options.get(path, {}))
    if tests and "tests" not in tests:
        native.test_suite(name = "tests", tests = [":" + target for target in tests])
