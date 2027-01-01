"""Public API for declared MSBuild graphs, artifacts and executable tests."""

load("//msbuild:graph.bzl", _MSBuildGraphInfo = "MSBuildGraphInfo", _msbuild_graph = "msbuild_graph", _msbuild_graph_binary = "msbuild_graph_binary", _msbuild_graph_layout = "msbuild_graph_layout", _msbuild_graph_output = "msbuild_graph_output", _msbuild_graph_test = "msbuild_graph_test", _msbuild_restore_output = "msbuild_restore_output")
load("//msbuild:groups.bzl", _msbuild_project_group = "msbuild_project_group")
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
msbuild_restore_output = _msbuild_restore_output

def _project_contract(name, contract):
    if contract != None:
        return contract
    if not native.package_name():
        return ":contract"
    msbuild_contract(
        name = name + "_contract",
        group = ":" + name + "_group",
        tags = ["manual"],
        visibility = ["//visibility:private"],
    )
    return ":" + name + "_contract"

def _project(name, project, framework, output_type, expose, *, frameworks = None, contract = None, cache_restore = None, srcs = [], shared_srcs = [], deps = [], assembly_name = None, output_path = None, **kwargs):
    require_static(project = project, srcs = srcs, deps = deps, output_type = output_type)
    if frameworks != None:
        require_static(frameworks = frameworks, framework = framework)
        if type(frameworks) not in ["list", "tuple"] or not frameworks:
            fail("frameworks must be a nonempty list of target frameworks")
        if framework != None and framework not in frameworks:
            fail("The exposed framework must be listed in frameworks")
    references = [native.package_relative_label(dep) for dep in deps]
    project_label = native.package_relative_label(project)
    project = project_label.package + "/" + project_label.name if project_label.package else project_label.name
    visibility = kwargs.get("visibility")

    # A contract depends only on groups. Builds consume the contract and the
    # dependency builds, never their launchers, test targets or layouts.
    # Keep testonly on the exposed target so production and test projects
    # can still share a contract.
    msbuild_project_group(
        name = name + "_group",
        projects = [project],
        framework = framework if frameworks == None else None,
        frameworks = frameworks,
        srcs = [project_label] + [src for src in srcs if native.package_relative_label(src) != project_label],
        shared_srcs = shared_srcs,
        deps = [dep.same_package_label(dep.name + "_group") for dep in references],
        assembly_names = {project: assembly_name} if assembly_name != None else {},
        output_paths = {project: output_path} if output_path != None else {},
        executable_projects = [project] if output_type == "Exe" else [],
        winexe_projects = [project] if output_type == "WinExe" else [],
        tags = ["manual"],
        visibility = visibility,
    )
    msbuild_graph(
        name = name + "_graph",
        contract = _project_contract(name, contract),
        cache_restore = cache_restore,
        group = ":" + name + "_group",
        external_projects = [dep.same_package_label(dep.name + "_graph") for dep in references],
        split_outputs = True,
        tags = ["manual"],
        visibility = visibility,
    )
    selected = frameworks[0] if frameworks and framework == None else framework
    expose(name = name, graph = ":" + name + "_graph", project = project, framework = selected, **kwargs)

def msbuild_library(name, project, framework = None, *, frameworks = None, **kwargs):
    """Build a grouped library and expose its output layout.

    Args:
        name: Public layout target. Also declares <name>_group and <name>_graph.
        project: Package-relative .csproj, .fsproj or .vbproj path, automatically included in srcs.
        framework: Single target framework or exposed framework when frameworks is set.
        frameworks: All target frameworks. Exposes the first by default.
        **kwargs: srcs, shared_srcs, deps (direct project labels), contract (default :contract at the root,
            a private contract per project in subpackages), cache_restore (graph Restore override),
            assembly_name, output_path and layout attributes.
    """
    _project(name, project, framework, "Library", msbuild_graph_layout, frameworks = frameworks, **kwargs)

def msbuild_binary(name, project, framework = None, output_type = "Exe", *, frameworks = None, **kwargs):
    """Build a grouped executable and expose its launcher.

    Args:
        name: Public runnable target.
        project: Package-relative .csproj, .fsproj or .vbproj path.
        framework: Single target framework or exposed framework when frameworks is set.
        frameworks: All target frameworks. Exposes the first by default.
        output_type: Exe or WinExe.
        **kwargs: Same project options as msbuild_library and msbuild_graph_binary attributes.
    """
    require_static(output_type = output_type)
    if output_type not in ["Exe", "WinExe"]:
        fail("msbuild_binary requires output_type Exe or WinExe")
    _project(name, project, framework, output_type, msbuild_graph_binary, frameworks = frameworks, **kwargs)

def msbuild_test(name, project, framework = None, test_protocol = "executable", output_type = None, *, frameworks = None, **kwargs):
    """Build a grouped test project and expose its Bazel test.

    Args:
        name: Public test target.
        project: Package-relative .csproj, .fsproj or .vbproj path.
        framework: Single target framework or exposed framework when frameworks is set.
        frameworks: All target frameworks. Exposes the first by default.
        test_protocol: executable, mtp or vstest.
        output_type: Exe or WinExe. VSTest also accepts Library, its default.
        **kwargs: Same project options as msbuild_library and msbuild_graph_test attributes.
    """
    require_static(test_protocol = test_protocol, output_type = output_type)
    if output_type == None:
        output_type = "Library" if test_protocol == "vstest" else "Exe"
    if output_type not in ["Exe", "WinExe"] and not (test_protocol == "vstest" and output_type == "Library"):
        fail("msbuild_test requires output_type Exe or WinExe, or Library for vstest")
    _project(name, project, framework, output_type, msbuild_graph_test, frameworks = frameworks, test_protocol = test_protocol, **kwargs)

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
