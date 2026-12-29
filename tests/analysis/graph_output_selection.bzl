"""Selective output layout declarations and downstream consumer contracts."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild:defs.bzl", "msbuild_graph_binary", "msbuild_graph_layout", "msbuild_graph_layouts", "msbuild_graph_output", "msbuild_graph_test", "msbuild_runtime_layout")
load(":helpers.bzl", "action", "failure_test", "paths", "request")

_APP = "App/App.csproj"
_LIBRARY = "Library/Library.csproj"
_APP_DIR = "App/bin/Release/net11.0"
_LIBRARY_DIR = "Library/bin/Release/net11.0"

def _individual_files(env, targets):
    root = "tests/analysis/publication_application.graph/files/"
    for artifact, path in [
        ("implementation", _LIBRARY_DIR + "/Library.dll"),
        ("symbols", _LIBRARY_DIR + "/Library.pdb"),
        ("reference", "Library/obj/Release/net11.0/ref/Library.dll"),
    ]:
        env.expect.that_collection(paths(getattr(targets, artifact)[DefaultInfo].files)).contains_exactly([root + path])
        env.expect.that_collection(paths(action(getattr(targets, artifact + "_path"), "Symlink").inputs)).contains_exactly([root + path])

def _selected_layout(env, targets):
    for kind, directory in [("app", _APP_DIR), ("library", _LIBRARY_DIR)]:
        layout = action(getattr(targets, kind), "MSBuildGraphLayout")
        env.expect.that_bool(any([path.endswith("/extras/" + directory) for path in paths(layout.inputs)])).equals(True)

def _selected_paths(env, targets):
    root = "tests/analysis/publication_application.graph/"
    for kind in ["metadata", "nested_file", "nested_directory"]:
        target = getattr(targets, kind)
        inputs = paths(action(target, "MSBuildGraphOutput").inputs)
        env.expect.that_collection([path for path in inputs if path.startswith(root)]).contains_exactly([root + "extras/" + _APP_DIR])
        env.expect.that_bool(request(target, ".output.json")["workspace"].endswith(root + "extras")).equals(True)
    for kind in ["copy"]:
        target = getattr(targets, kind)
        inputs = paths(action(target, "MSBuildGraphOutputLayout").inputs)
        env.expect.that_collection([path for path in inputs if path.startswith(root)]).contains_exactly([
            root + "extras/" + _APP_DIR,
            root + "files/" + _LIBRARY_DIR + "/Library.dll",
            root + "copies/" + _APP_DIR + ".json",
        ])
        env.expect.that_bool(request(target, ".output.json")["workspace"].endswith(".output-layout")).equals(True)

def graph_output_selection_tests(name, graphs):
    """Register consumers for the grouped publication fixtures.

    Args:
        name: Test name prefix.
        graphs: None, app and library graph labels.
    """
    consumers = {}
    for artifact, path in [
        ("implementation", _LIBRARY_DIR + "/Library.dll"),
        ("symbols", _LIBRARY_DIR + "/Library.pdb"),
        ("reference", "Library/obj/Release/net11.0/ref/Library.dll"),
    ]:
        label = name + "_omitted_" + artifact
        msbuild_graph_output(name = label, graph = graphs["app"], project = _LIBRARY, artifact = artifact, tags = ["manual"])
        msbuild_graph_output(name = label + "_path", graph = graphs["app"], path = path, tags = ["manual"])
        consumers[artifact] = ":" + label
        consumers[artifact + "_path"] = ":" + label + "_path"
    analysis_test(name = name + "_omitted_individual_files", targets = consumers, impl = _individual_files)

    layouts = {}
    for kind, project in [("app", _APP), ("library", _LIBRARY)]:
        label = name + "_selected_" + kind + "_layout"
        msbuild_graph_layout(name = label, graph = graphs[kind], project = project, tags = ["manual"])
        layouts[kind] = ":" + label
    analysis_test(name = name + "_selected_layouts", targets = layouts, impl = _selected_layout)

    exports = {}
    for case, suffix, directory in [
        ("metadata", "/App.deps.json", False),
        ("nested_file", "/data/nested/message.txt", False),
        ("copy", "/Library.dll", False),
        ("nested_directory", "/data", True),
    ]:
        label = name + "_selected_" + case
        msbuild_graph_output(name = label, graph = graphs["app"], path = _APP_DIR + suffix, directory = directory, tags = ["manual"])
        exports[case] = ":" + label
    analysis_test(name = name + "_selected_paths", targets = exports, impl = _selected_paths)

    for case, path, directory in [
        ("directory", _LIBRARY_DIR, True),
        ("parent_directory", "Library", True),
        ("metadata_file", _LIBRARY_DIR + "/Library.deps.json", False),
        ("copy_file", _LIBRARY_DIR + "/App.dll", False),
    ]:
        label = name + "_omitted_" + case
        msbuild_graph_output(name = label, graph = graphs["app"], path = path, directory = directory, tags = ["manual"])
        failure_test(label + "_test", ":" + label, "Output layout omitted for " + _LIBRARY)

    label = name + "_omitted_layout"
    msbuild_graph_layout(name = label, graph = graphs["app"], project = _LIBRARY, tags = ["manual"])
    failure_test(label + "_test", ":" + label, "Output layout omitted for " + _LIBRARY)
    label = name + "_omitted_batch"
    msbuild_graph_layouts(name = label, graph = graphs["app"], projects = {_APP + "|net11.0": "app", _LIBRARY + "|net11.0": "library"}, tags = ["manual"])
    failure_test(label + "_test", ":" + label, "Output layout omitted for " + _LIBRARY)

    for case, attrs in [
        ("binary", {"project": _APP, "native_runfiles": False}),
        ("legacy_binary", {"assembly": _APP_DIR + "/App.dll"}),
        ("runfiles", {"project": _APP, "native_runfiles": True}),
        ("automatic_runfiles", {"project": _APP}),
    ]:
        label = name + "_omitted_" + case
        msbuild_graph_binary(name = label, graph = graphs["library"], tags = ["manual"], **attrs)
        failure_test(label + "_test", ":" + label, "Output layout omitted for " + _APP)
    label = name + "_omitted_test"
    msbuild_graph_test(name = label, graph = graphs["none"], project = _APP, tags = ["manual"])
    failure_test(label + "_test", ":" + label, "Output layout omitted for " + _APP)

    label = name + "_omitted_runtime_layout"
    msbuild_runtime_layout(
        name = label,
        graph = graphs["app"],
        projects = [_LIBRARY + "|net11.0"],
        version = "11.0.0",
        target_framework = "net11.0",
        target_framework_moniker = ".NETCoreApp,Version=v11.0",
        runtime_identifier = "linux-arm64",
        tags = ["manual"],
    )
    failure_test(label + "_test", ":" + label, "Output layout omitted for " + _LIBRARY)

    label = name + "_omitted_workspace_fallback"
    msbuild_graph_output(name = label, graph = graphs["app"], path = "other/file.txt", tags = ["manual"])
    failure_test(label + "_test", ":" + label, "No complete workspace output for other/file.txt")
