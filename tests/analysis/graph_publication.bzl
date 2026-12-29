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
    dependencies = [dep[ProjectGroupContractInfo].group for dep in ctx.attr.deps]
    groups = {}
    scopes = {}
    owners = {}
    for dep in dependencies:
        groups.update(dep.groups)
        scopes.update(dep.scopes)
        owners.update(dep.owners)
    metadata = {
        path: struct(framework = "net11.0", assembly = path.split("/")[-1].removesuffix(".csproj") + ".dll", kind = "Exe" if path.startswith("App/") else "Library")
        for path in ctx.attr.projects
    }
    groups[label] = struct(projects = metadata, deps = [dep.label for dep in dependencies])
    owners.update({path: label for path in ctx.attr.projects})
    scopes[label] = struct(plan = label, owners = owners)
    group = struct(
        label = label,
        projects = ctx.attr.projects,
        groups = groups,
        owners = owners,
        plan = label,
        scopes = scopes,
        srcs = sources,
        shared_srcs = depset(),
        closure_srcs = depset(transitive = [sources] + [dep.closure_srcs for dep in dependencies]),
    )
    return [
        DefaultInfo(files = depset([ctx.file.contract])),
        ProjectGroupContractInfo(
            sync = ctx.attr.sync,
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
        "projects": attr.string_list(default = _PROJECTS),
        "deps": attr.label_list(providers = [ProjectGroupContractInfo]),
        "sync": attr.string(default = "publication_sync"),
    },
    toolchains = ["//msbuild:toolchain_type"],
)

def _publication(env, target, directories, workspace):
    graph = target[MSBuildGraphInfo]
    plan = request(target, ".publication.json")
    env.expect.that_collection(plan["Directories"]).contains_exactly(directories)
    env.expect.that_collection(plan.get("OmittedDirectories", [])).contains_exactly([directory for directory in _DIRECTORIES if directory not in directories])
    env.expect.that_bool("Copies" in plan).equals(False)
    env.expect.that_collection(plan["GroupedOutputs"].keys()).contains_exactly(_DIRECTORIES)
    env.expect.that_str(type(graph.boundary.runtime_files)).equals("depset")
    env.expect.that_collection([owner for owner, _, _ in graph.boundary.runtime_files.to_list()]).contains_exactly(_PROJECTS)
    files = []
    for project, directory, assembly in zip(_PROJECTS, _DIRECTORIES, ["App", "Library"]):
        files.extend([directory + "/" + assembly + suffix for suffix in [".dll", ".pdb"]])
        files.append(project.rsplit("/", 1)[0] + "/obj/Release/net11.0/ref/" + assembly + ".dll")
        product = graph.boundary.products[project]
        env.expect.that_bool(product.runtime.layout_omitted).equals(directory not in directories)
        env.expect.that_bool(product.runtime.index != None).equals(directory in directories)
        env.expect.that_bool(plan["GroupedOutputs"][directory] == [directory + "/" + assembly + suffix for suffix in [".dll", ".pdb"]]).equals(True)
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

def _shared_products(env, targets):
    runtime = targets.root[MSBuildGraphInfo].boundary.runtime_files
    env.expect.that_collection([owner for owner, _, _ in runtime.to_list()]).contains_exactly(["Leaf/Leaf.csproj", "Left/Left.csproj", "Right/Right.csproj", "App/App.csproj"])
    env.expect.that_collection(paths(targets.root[MSBuildGraphInfo].boundary.runtime_inputs_files)).contains_exactly([
        file.short_path
        for _, dll, pdb in runtime.to_list()
        for file in [dll, pdb]
    ])
    leaf_plan = request(targets.leaf, ".publication.json")
    env.expect.that_bool("GroupedOutputs" in leaf_plan).equals(False)
    env.expect.that_dict(leaf_plan["Copies"]).contains_exactly({})
    rows = targets.root[MSBuildGraphInfo].boundary.product_rows
    env.expect.that_str(type(rows)).equals("depset")
    env.expect.that_collection([path for path, _ in rows.to_list()]).contains_exactly(["Leaf/Leaf.csproj", "Left/Left.csproj", "Right/Right.csproj", "App/App.csproj"])
    products = dict(rows.to_list())
    leaf = targets.leaf[MSBuildGraphInfo].boundary.products["Leaf/Leaf.csproj"]
    env.expect.that_collection(targets.root[MSBuildGraphInfo].boundary.products.keys()).contains_exactly(["App/App.csproj"])
    env.expect.that_collection(paths(targets.root[MSBuildGraphInfo].boundary.compiler_files)).contains_exactly([
        file.short_path
        for _, product in rows.to_list()
        for file in [product.compile.reference, product.compile.dependencies]
        if file
    ])
    staging = targets.root[MSBuildGraphInfo].boundary.compiler_staging
    env.expect.that_str(type(staging)).equals("depset")
    env.expect.that_int(len(staging.to_list())).equals(6)
    env.expect.that_bool(products["Leaf/Leaf.csproj"] == leaf).equals(True)
    inputs = paths(action(targets.root, "MSBuildGraph").inputs)
    for project in ["Leaf", "Left", "Right"]:
        product = products[project + "/" + project + ".csproj"]
        env.expect.that_collection(inputs).contains(product.compile.reference.short_path)
        env.expect.that_collection(inputs).not_contains(product.runtime.implementation.short_path)
        env.expect.that_collection(inputs).not_contains(product.runtime.symbols.short_path)
        if product.compile.dependencies:
            env.expect.that_collection(inputs).contains(product.compile.dependencies.short_path)
    env.expect.that_bool(products["Leaf/Leaf.csproj"].runtime.layout_omitted).equals(True)
    ordinary = targets.ordinary[MSBuildGraphInfo].boundary.products
    env.expect.that_str(type(ordinary)).equals("dict")
    env.expect.that_bool(ordinary["Leaf/Leaf.csproj"] == leaf).equals(True)
    env.expect.that_collection(ordinary.keys()).contains_exactly(["Leaf/Leaf.csproj", "Consumer/Consumer.csproj"])
    env.expect.that_collection(paths(action(targets.ordinary, "MSBuildGraph").inputs)).contains(leaf.compile.reference.short_path)

def _compiler_staging(env, target, unified):
    build = action(target, "MSBuildGraph")
    products = dict(target[MSBuildGraphInfo].boundary.product_rows.to_list())
    expected = {}
    for project in ["Leaf", "Left", "Right"]:
        product = products[project + "/" + project + ".csproj"]
        destination = ".graph-refs/" + project + "/bin/Release/net11.0/" + project + ".dll"
        expected[destination] = product.compile.reference.path
        if product.compile.dependencies:
            expected[destination + ".references.json"] = product.compile.dependencies.path
    if unified:
        data = request(target, ".graph-request.json")
        actual = {item["destination"]: item["source"] for item in data["inputs"] if item["destination"].startswith(".graph-refs/")}
        env.expect.that_dict(actual).contains_exactly(expected)
        env.expect.that_int(len([item for item in data["inputs"] if item["destination"].startswith(".graph-refs/")])).equals(len(expected))
    else:
        for destination, source in expected.items():
            env.expect.that_int(len([arg for arg in build.argv if arg == source])).equals(1)
            env.expect.that_int(len([arg for arg in build.argv if arg == destination])).equals(1)

def _product_tests(name):
    common = {"runner": ":runner_payload", "split_outputs": True, "output_layouts": [], "tags": ["manual"]}
    for group, project, deps in [
        ("leaf", "Leaf", []),
        ("left", "Left", [":product_leaf_contract"]),
        ("right", "Right", [":product_leaf_contract"]),
        ("root", "App", [":product_left_contract", ":product_right_contract"]),
    ]:
        _group_contract(name = "product_" + group + "_contract", projects = [project + "/" + project + ".csproj"], deps = deps, tags = ["manual"])
    msbuild_graph(name = "product_leaf", contract = ":product_leaf_contract", **common)
    msbuild_graph(name = "product_other_leaf", contract = ":product_leaf_contract", **common)
    for branch in ["left", "right"]:
        msbuild_graph(name = "product_" + branch, contract = ":product_" + branch + "_contract", external_projects = [":product_leaf"], **common)
    msbuild_graph(name = "product_other_left", contract = ":product_left_contract", external_projects = [":product_leaf"], **common)
    msbuild_graph(name = "product_conflicting_right", contract = ":product_right_contract", external_projects = [":product_other_leaf"], **common)
    msbuild_graph(name = "product_root", contract = ":product_root_contract", external_projects = [":product_left", ":product_right"], **common)
    msbuild_graph(
        name = "product_ordinary",
        contract = "contract.json",
        runner = ":runner_payload",
        split_outputs = True,
        srcs = ["App.csproj"],
        entry_projects = ["Consumer/Consumer.csproj"],
        project_references = {"Consumer/Consumer.csproj": ["Leaf/Leaf.csproj"], "Leaf/Leaf.csproj": []},
        project_inputs = {"Consumer/Consumer.csproj": [], "Leaf/Leaf.csproj": []},
        external_projects = [":product_leaf"],
        project_outputs = {"Consumer/Consumer.csproj|net11.0": ["consumer", "Consumer.dll", "Library"], "Leaf/Leaf.csproj|net11.0": ["Leaf/bin/Release/net11.0", "Leaf.dll", "Library"]},
        project_artifacts = {"Consumer/Consumer.csproj|net11.0": ["consumer/ref/Consumer.dll", "consumer/Consumer.pdb"], "Leaf/Leaf.csproj|net11.0": ["Leaf/obj/Release/net11.0/ref/Leaf.dll", "Leaf/bin/Release/net11.0/Leaf.pdb"]},
        tags = ["manual"],
    )
    analysis_test(name = name + "_shared_products", targets = {"root": ":product_root", "leaf": ":product_leaf", "ordinary": ":product_ordinary"}, impl = _shared_products)
    for unified in [False, True]:
        analysis_test(
            name = name + "_compiler_staging_" + ("unified" if unified else "shell"),
            target = ":product_root",
            config_settings = {
                "//command_line_option:extra_toolchains": [str(Label(":native_launcher_unified_" + rid)) for rid in ["osx", "linux_arm64", "linux_x64"]] if unified else [],
                str(Label("//msbuild:native_helpers")): False,
            },
            impl = lambda env, target, unified = unified: _compiler_staging(env, target, unified),
        )
    for case, deps, message in [
        ("conflict", [":product_left", ":product_conflicting_right"], "Multiple producers for external project: Leaf/Leaf.csproj"),
        ("missing", [":product_left"], "Missing direct external project group builds:"),
        ("unexpected", [":product_leaf", ":product_right"], "Unexpected or duplicate direct external project group:"),
        ("duplicate", [":product_left", ":product_other_left", ":product_right"], "Unexpected or duplicate direct external project group:"),
    ]:
        msbuild_graph(name = "product_" + case, contract = ":product_root_contract", external_projects = deps, **common)
        failure_test(name + "_products_" + case, ":product_" + case, message)

def publication_tests(name):
    """Register default, selection and invalid producer contract controls.

    Args:
      name: Test name prefix.
    """
    _group_contract(name = "publication_contract", tags = ["manual"])
    _product_tests(name)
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
