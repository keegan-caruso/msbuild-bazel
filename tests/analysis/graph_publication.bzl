"""Project output layout selection through the public graph macro."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("@rules_testing//lib:util.bzl", "TestingAspectInfo")
load("//msbuild:defs.bzl", "MSBuildPackageLockInfo", "msbuild_graph")
load("//msbuild:graph.bzl", "MSBuildGraphInfo")
load("//msbuild:groups.bzl", "ProjectGroupContractInfo")
load(":graph_output_selection.bzl", "graph_output_selection_tests")
load(":helpers.bzl", "action", "failure_test", "paths", "request")

_PROJECTS = ["App/App.csproj", "Library/Library.csproj"]
_DIRECTORIES = ["App/bin/Release/net11.0", "Library/bin/Release/net11.0"]

def _group_contract_impl(ctx):
    # Supply contract metadata without running Sync or requiring root-package
    # source fixtures. The production selector validates these same providers.
    tc = ctx.toolchains["//msbuild:toolchain_type"]
    label = str(ctx.label)
    sources = depset(ctx.files.srcs)
    metadata = {
        path: struct(framework = "net11.0", assembly = path.split("/")[-1].removesuffix(".csproj") + ".dll", kind = "Exe" if path.startswith("App/") else "Library")
        for path in _PROJECTS
    }
    group = struct(
        label = label,
        projects = _PROJECTS,
        groups = {label: struct(projects = metadata, deps = [])},
        owners = {path: label for path in _PROJECTS},
        srcs = sources,
        shared_srcs = depset(),
        closure_srcs = sources,
    )
    return [
        DefaultInfo(files = depset([ctx.file.contract])),
        ProjectGroupContractInfo(
            sync = label,
            group = group,
            configuration = "Release",
            framework = "",
            dotnet = tc.dotnet,
            sdk = tc.sdk,
            sdk_version = tc.sdk_version,
            package_lock = ctx.attr.package_lock,
            restore_sources_only = True,
            compile_placeholders = False,
        ),
    ]

_group_contract = rule(
    implementation = _group_contract_impl,
    attrs = {
        "contract": attr.label(default = ":contract.json", allow_single_file = True),
        "srcs": attr.label_list(default = [":App.csproj", ":Library.csproj"], allow_files = True),
        "package_lock": attr.label(providers = [MSBuildPackageLockInfo]),
    },
    toolchains = ["//msbuild:toolchain_type"],
)

def _publication(env, target, directories, workspace):
    graph = target[MSBuildGraphInfo]
    plan = request(target, ".publication.json")
    env.expect.that_collection(plan["Directories"]).contains_exactly(directories)
    env.expect.that_collection(plan.get("OmittedDirectories", [])).contains_exactly([directory for directory in _DIRECTORIES if directory not in directories])
    env.expect.that_collection(plan["Copies"].keys()).contains_exactly(_DIRECTORIES)
    files = []
    for project, directory, assembly in zip(_PROJECTS, _DIRECTORIES, ["App", "Library"]):
        files.extend([directory + "/" + assembly + suffix for suffix in [".dll", ".pdb"]])
        files.append(project.rsplit("/", 1)[0] + "/obj/Release/net11.0/ref/" + assembly + ".dll")
        product = graph.boundary.products[project]
        env.expect.that_bool(product.runtime.layout_omitted).equals(directory not in directories)
        env.expect.that_bool(product.runtime.index != None).equals(directory in directories)
        child = _DIRECTORIES[1] + "/Library" if assembly == "App" else _DIRECTORIES[0] + "/App"
        env.expect.that_collection(plan["Copies"][directory]).contains_exactly([child + suffix for suffix in [".dll", ".pdb"]])
    env.expect.that_collection(plan["Files"]).contains_exactly(files)
    env.expect.that_collection(plan["References"]).contains_exactly([_DIRECTORIES[1] + "/Library.dll"])
    env.expect.that_collection(graph.artifacts.trees.keys()).contains_exactly(directories)
    env.expect.that_collection(graph.artifacts.indexes.keys()).contains_exactly(directories)
    outputs = paths(action(target, "MSBuildGraph").outputs)
    root = "tests/analysis/" + target.label.name + ".graph/"
    env.expect.that_collection([path for path in outputs if path.startswith(root + "extras/")]).contains_exactly([root + "extras/" + directory for directory in directories])
    env.expect.that_collection([path for path in outputs if path.startswith(root + "copies/")]).contains_exactly([root + "copies/" + directory + ".json" for directory in directories])
    env.expect.that_collection(paths(target[OutputGroupInfo].workspace)).has_size(1 if workspace else 0)
    env.expect.that_bool("MSBuildGraphWorkspace" in [action.mnemonic for action in target[TestingAspectInfo].actions]).equals(workspace)

def publication_tests(name):
    """Register default, selection and invalid producer contract controls.

    Args:
      name: Test name prefix.
    """
    _group_contract(name = "publication_contract", tags = ["manual"])
    _group_contract(name = "publication_locked_contract", package_lock = ":package_lock", tags = ["manual"])
    common = {"contract": ":publication_contract", "runner": ":runner_payload", "split_outputs": True, "tags": ["manual"]}
    graph_output_selection_tests(name, graphs = {"none": ":publication_none", "app": ":publication_application", "library": ":publication_library"})
    for case, attrs, directories in [
        ("default", {}, _DIRECTORIES),
        ("none", {"output_layouts": []}, []),
        ("application", {"output_layouts": [_PROJECTS[0]]}, [_DIRECTORIES[0]]),
        ("library", {"output_layouts": [_PROJECTS[1]]}, [_DIRECTORIES[1]]),
        ("all", {"output_layouts": list(reversed(_PROJECTS))}, _DIRECTORIES),
        ("locked", {"output_layouts": [_PROJECTS[1]], "contract": ":publication_locked_contract"}, [_DIRECTORIES[1]]),
    ]:
        target = "publication_" + case
        msbuild_graph(name = target, **(common | attrs))
        analysis_test(
            name = name + "_output_layouts_" + case,
            target = ":" + target,
            impl = lambda env, target, directories = directories: _publication(env, target, directories, len(directories) == len(_DIRECTORIES)),
        )
    for case, attrs, message in [
        ("duplicate", {"output_layouts": [_PROJECTS[0], _PROJECTS[0]]}, "Duplicate project in output_layouts: " + _PROJECTS[0]),
        ("unknown", {"output_layouts": ["Missing/Missing.csproj"]}, "output_layouts requires an owned project path: Missing/Missing.csproj"),
        ("unsafe", {"output_layouts": ["../App/App.csproj"]}, "output_layouts requires an owned project path: ../App/App.csproj"),
        ("unsplit", {"split_outputs": False, "output_layouts": []}, "output_layouts requires split_outputs on a grouped Build"),
        ("publish", {"target": "Publish", "output_layouts": []}, "output_layouts requires split_outputs on a grouped Build"),
        ("ordinary", {"contract": "contract.json", "srcs": ["App.csproj"], "output_layouts": []}, "output_layouts requires split_outputs on a grouped Build"),
    ]:
        target = "publication_" + case
        msbuild_graph(name = target, **(common | attrs))
        failure_test(name + "_output_layouts_" + case, ":" + target, message)
