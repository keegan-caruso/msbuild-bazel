"""Overlapping consumers of one deferred grouped runtime closure."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("@rules_testing//lib:util.bzl", "TestingAspectInfo")
load("//msbuild:defs.bzl", "msbuild_graph_binary", "msbuild_graph_test")
load("//msbuild:graph.bzl", "msbuild_graph_generated")
load("//msbuild/testing:defs.bzl", "msbuild_graph")
load(":helpers.bzl", "failure_test", "paths", "request")

_APP = "App/bin/Release/net11.0"
_DATA_PATH = "data/space ' $value.txt"

def _entries(root):
    entries = [
        (root + "extras/" + _APP, "", True, ""),
        (root + "files/" + _APP + "/App.dll", "App.dll", False, ""),
        (root + "files/" + _APP + "/App.pdb", "App.pdb", False, ""),
    ]
    for name, producer in [("Leaf", "leaf"), ("Left", "left"), ("Right", "right")]:
        for extension in [".dll", ".pdb"]:
            source = "tests/analysis/product_" + producer + ".graph/files/" + name + "/bin/Release/net11.0/" + name + extension
            entries.append((source, name + extension, False, root + "copies/" + _APP + ".json"))
    return entries

def _manifests(env, targets, protocols, root):
    expected = _entries(root)
    files = [source for source, _path, _directory, _copies in expected] + [root + "copies/" + _APP + ".json"]
    for name in protocols:
        target = getattr(targets, name)
        launch = request(target, ".launch.json")
        env.expect.that_str(launch["entry"]).equals("")
        env.expect.that_str(launch["assembly"]).equals("App")
        env.expect.that_str(launch["testOptions"]["protocol"]).equals(protocols[name])
        if protocols[name] == "vstest":
            env.expect.that_str(launch["testOptions"]["runner"]).equals("_main/tests/analysis/package.package/Runner.dll")
        env.expect.that_collection([
            (entry["source"], entry["path"], entry["directory"], entry.get("copies", ""))
            for entry in launch["runtimeLayout"]
        ]).contains_exactly([
            ("_main/" + source, path, directory, "_main/" + copies if copies else "")
            for source, path, directory, copies in expected
        ])
        env.expect.that_collection([entry["path"] for entry in launch["data"]]).contains_exactly([_DATA_PATH, "data/license"])
        license = [entry["source"] for entry in launch["data"] if entry["path"] == "data/license"][0]
        env.expect.that_bool(license.startswith("../") or license.startswith("_main/")).equals(False)
        env.expect.that_collection(paths(target[DefaultInfo].files)).contains_exactly(files)
        runfiles = paths(target[DefaultInfo].default_runfiles.files)
        env.expect.that_collection([path for path in runfiles if ".graph/" in path]).contains_exactly(files)
        actions = [action.mnemonic for action in target[TestingAspectInfo].actions]
        env.expect.that_collection(actions).not_contains("MSBuildGraphRuntime")
        env.expect.that_collection(actions).not_contains("MSBuildRunfilesMetadata")

def _posix_defaults(env, targets):
    for target in [targets.binary, targets.test, targets.native_binary, targets.native_test]:
        actions = [action.mnemonic for action in target[TestingAspectInfo].actions]
        env.expect.that_collection(actions).contains("MSBuildRunfilesMetadata")
        env.expect.that_collection(actions).not_contains("MSBuildGraphRuntime")
        root = "tests/analysis/" + target.label.name + ".app/"
        data = [root + _DATA_PATH, root + "data/license"]
        env.expect.that_collection(paths(target[DefaultInfo].files)).contains_at_least(data + [root + "App.dll", root + "App.deps.json"])
        entries = target[DefaultInfo].default_runfiles.symlinks.to_list()
        env.expect.that_collection([(link.path, link.target_file.short_path) for link in entries if link.path.startswith(root)]).contains_exactly([(path, path) for path in data])
    for target in [targets.opt_out, targets.opt_out_test, targets.writable]:
        actions = [action.mnemonic for action in target[TestingAspectInfo].actions]
        env.expect.that_collection(actions).contains("MSBuildGraphRuntime")
        env.expect.that_collection(actions).not_contains("MSBuildRunfilesMetadata")

def _empty_manifest(env, target):
    launch = request(target, ".launch.json")
    env.expect.that_collection([entry["path"] for entry in launch["runtimeLayout"]]).contains_exactly(["", "Leaf.dll", "Leaf.pdb"])
    env.expect.that_bool(any([entry.get("copies") for entry in launch["runtimeLayout"]])).equals(False)
    env.expect.that_collection(paths(target[DefaultInfo].files)).has_size(3)

def deferred_launcher_tests(name, windows, posix, cross):
    """Check protocol and input parity across overlapping launch consumers.

    Args:
        name: Target name prefix.
        windows: Native Windows platform/toolchain settings.
        posix: Native POSIX platform/toolchain settings.
        cross: Cross-target managed POSIX launcher settings.
    """
    graph = name + "_graph"
    root = "tests/analysis/" + graph + ".graph/"
    msbuild_graph_generated(
        name = graph,
        contract = ":product_root_contract",
        external_projects = [":product_left", ":product_right"],
        runner = ":runner_payload",
        split_outputs = True,
        output_layouts = ["App/App.csproj"],
        runfiles_extras = {_APP: []},
        tags = ["manual"],
    )
    common = {
        "graph": ":" + graph,
        "project": "App/App.csproj",
        "data_paths": {":payload.txt": _DATA_PATH, "@platforms//:LICENSE": "data/license"},
        "tags": ["manual"],
    }
    targets = {}
    protocols = {}
    for number in range(12):
        key = "mtp_" + str(number)
        target = name + "_" + key
        msbuild_graph_test(name = target, test_protocol = "mtp", **common)
        targets[key] = ":" + target
        protocols[key] = "mtp"
    target = name + "_vstest"
    msbuild_graph_test(name = target, test_protocol = "vstest", test_runner = {":package": "Runner.dll"}, **common)
    targets["vstest"] = ":" + target
    protocols["vstest"] = "vstest"
    analysis_test(
        name = name + "_overlapping_posix",
        targets = targets,
        config_settings = posix,
        impl = lambda env, targets: _manifests(env, targets, protocols, root),
    )
    analysis_test(
        name = name + "_managed_posix",
        targets = {"mtp_0": targets["mtp_0"]},
        config_settings = cross,
        impl = lambda env, targets: _manifests(env, targets, {"mtp_0": "mtp"}, root),
    )
    target = name + "_binary"
    msbuild_graph_binary(name = target, **common)
    defaults = {"binary": ":" + target}
    for suffix, launcher, attrs in [
        ("test", msbuild_graph_test, {}),
        ("native_binary", msbuild_graph_binary, {"native_runfiles": True}),
        ("native_test", msbuild_graph_test, {"native_runfiles": True}),
        ("opt_out", msbuild_graph_binary, {"native_runfiles": False}),
        ("opt_out_test", msbuild_graph_test, {"native_runfiles": False}),
        ("writable", msbuild_graph_test, {"test_output_dirs": ["logs"]}),
    ]:
        label = name + "_" + suffix
        launcher(name = label, **(common | attrs))
        defaults[suffix] = ":" + label
    analysis_test(name = name + "_posix_defaults", targets = defaults, config_settings = posix, impl = _posix_defaults)
    windows_targets = {"binary": ":" + target, "mtp_0": targets["mtp_0"], "vstest": targets["vstest"]}
    analysis_test(
        name = name + "_windows",
        targets = windows_targets,
        config_settings = windows,
        impl = lambda env, targets: _manifests(env, targets, {"binary": "application", "mtp_0": "mtp", "vstest": "vstest"}, root),
    )
    singleton = name + "_singleton_graph"
    msbuild_graph(name = singleton, contract = ":product_leaf_contract", runner = ":runner_payload", split_outputs = True, output_layouts = ["Leaf/Leaf.csproj"], tags = ["manual"])
    msbuild_graph_test(name = name + "_singleton", graph = ":" + singleton, project = "Leaf/Leaf.csproj", test_protocol = "vstest", tags = ["manual"])
    analysis_test(name = name + "_empty_candidates", target = ":" + name + "_singleton", config_settings = cross, impl = _empty_manifest)
    for suffix, data, message in [
        ("conflicting_data", {":payload.txt": "App.dll"}, "Unsafe or conflicting runfile: App.dll"),
        ("metadata_collision", {":payload.txt": "app.DEPS.json"}, "Unsafe or conflicting runfile: app.DEPS.json"),
        ("nested_collision", {":payload.txt": "app.dll/input"}, "Conflicting runfile: app.dll/input"),
        ("multiple_data_files", {":sdk_files": "data"}, "data_paths requires one file per label"),
    ]:
        target = name + "_" + suffix
        msbuild_graph_binary(name = target, native_runfiles = True, **(common | {"data_paths": data}))
        failure_test(target + "_test", ":" + target, message)
    native.test_suite(name = name, tests = [name + suffix for suffix in ["_overlapping_posix", "_managed_posix", "_posix_defaults", "_windows", "_empty_candidates", "_conflicting_data_test", "_metadata_collision_test", "_nested_collision_test", "_multiple_data_files_test"]])
