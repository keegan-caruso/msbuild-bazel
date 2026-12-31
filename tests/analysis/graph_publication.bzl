"""Project output layout selection through the public graph macro."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("@rules_testing//lib:util.bzl", "TestingAspectInfo")
load("//msbuild:defs.bzl", "MSBuildGraphInfo", "MSBuildPackageLockInfo")
load("//msbuild:graph.bzl", "msbuild_graph_generated")
load("//msbuild:groups.bzl", "ProjectGroupContractsInfo", "ProjectGroupInfo")

# Exercise the production metadata factory and the Sync boundary directly.
# buildifier: disable=bzl-visibility
load("//msbuild/private:group_metadata.bzl", "declare_group", "group_scopes", "group_selection_errors")
load("//msbuild/testing:defs.bzl", "msbuild_graph")
load(":graph_output_selection.bzl", "graph_output_selection_tests")
load(":helpers.bzl", "action", "failure_test", "paths", "request")

_PROJECTS = ["App/App.csproj", "Library/Library.csproj"]
_DIRECTORIES = ["App/bin/Release/net11.0", "Library/bin/Release/net11.0"]

def _group_contract_impl(ctx):
    # Supply contract metadata without running Sync or requiring root-package
    # source fixtures. The production selector validates these same providers.
    tc = ctx.toolchains["//msbuild:toolchain_type"]
    sources = ctx.files.srcs
    dependencies = [dep[ProjectGroupInfo] for dep in ctx.attr.deps]
    metadata = {
        path: struct(framework = "net11.0", assembly = path.split("/")[-1].removesuffix(".csproj") + ".dll", kind = "Exe" if path.startswith("App/") else "Library")
        for path in ctx.attr.projects
    }
    group = ProjectGroupInfo(**declare_group(ctx, metadata, sources, ctx.files.shared_srcs, [file.path for file in ctx.files.srcs], [file.path for file in ctx.files.shared_srcs], dependencies))
    scopes = group_scopes(group)
    return [
        DefaultInfo(files = depset([ctx.file.contract])),
        group,
        ProjectGroupContractsInfo(
            label = ctx.attr.sync,
            group = group,
            contracts = {label: ctx.file.contract for label in scopes},
            plans = {label: scope.plan for label, scope in scopes.items()},
            selection_errors = group_selection_errors(scopes),
            configuration = "Release",
            framework = "",
            dotnet = tc.dotnet,
            sdk = tc.sdk,
            sdk_identity = tc.sdk_identity,
            sdk_version = tc.sdk_version,
            package_lock = ctx.attr.package_lock,
            restore_sources_only = True,
            compile_placeholders = ctx.attr.compile_placeholders,
        ),
    ]

_group_contract = rule(
    implementation = _group_contract_impl,
    attrs = {
        "contract": attr.label(default = ":contract.json", allow_single_file = True),
        "srcs": attr.label_list(default = [":App.csproj", ":Library.csproj"], allow_files = True),
        "shared_srcs": attr.label_list(allow_files = True),
        "compile_placeholders": attr.bool(),
        "package_lock": attr.label(providers = [MSBuildPackageLockInfo]),
        "projects": attr.string_list(default = _PROJECTS),
        "deps": attr.label_list(providers = [ProjectGroupInfo]),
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

def _sync_scope_probe(ctx):
    # Exercise the exact ownership validation used by grouped prepare_sync,
    # without requiring the root-package-only Sync declaration or a real SDK.
    scopes = group_scopes(ctx.attr.group[ProjectGroupInfo])
    return [DefaultInfo(files = depset([scope.plan for scope in scopes.values()]))]

_sync_scopes = rule(
    implementation = _sync_scope_probe,
    attrs = {"group": attr.label(providers = [ProjectGroupInfo])},
)

def _chain_metadata(env, target):
    group = target[ProjectGroupInfo]
    scopes = group_scopes(group)
    env.expect.that_int(len(scopes)).equals(32)
    env.expect.that_int(len(group.records.to_list())).equals(32)
    plan = request(target, ".groups.json")
    env.expect.that_str(plan["root"]).equals(group.label)
    env.expect.that_collection(plan["groups"].keys()).contains_exactly(scopes.keys())
    for label, scope in scopes.items():
        env.expect.that_collection(plan["groups"][label]["projects"].keys()).contains_exactly(scope.projects)
        env.expect.that_collection(plan["groups"][label]["deps"]).contains_exactly(scope.deps)
        env.expect.that_collection(plan["groups"][label]["sources"]).contains_exactly(scope.sources)
        env.expect.that_collection(paths(scope.srcs)).contains_exactly(["tests/analysis/App.csproj", "tests/analysis/Library.csproj"])

def _selection_errors(env, _target):
    def scope(deps, products):
        return struct(deps = deps, products = tuple([
            (path, struct(assembly = assembly, framework = "net11.0", kind = kind))
            for path, assembly, kind in products
        ]))

    scopes = {
        "leaf": scope([], [("Leaf.csproj", "Leaf.dll", "Library")]),
        "left": scope(["leaf"], [("Left.csproj", "Same.dll", "Library")]),
        "right": scope(["leaf"], [("Right.csproj", "same.dll", "Library")]),
        "join": scope(["left", "right"], [("Join.csproj", "Join.dll", "Library")]),
        "app": scope(["left"], [("App.csproj", "App.dll", "Exe")]),
        "consumer": scope(["app"], [("Consumer.csproj", "Consumer.dll", "Library")]),
        "local": scope([], [("One.csproj", "Local.dll", "Library"), ("Two.csproj", "LOCAL.dll", "Library")]),
    }
    errors = group_selection_errors(scopes)
    env.expect.that_collection(errors.keys()).contains_exactly(["join", "local"])
    env.expect.that_str(errors["join"]).equals("Split group contracts require distinct assembly names: same.dll")
    env.expect.that_str(errors["local"]).equals("Split group contracts require distinct assembly names: LOCAL.dll")

def _metadata_tests(name):
    for index in range(32):
        _group_contract(
            name = "metadata_chain_" + str(index),
            projects = ["Chain%d/Chain%d.csproj" % (index, index)],
            deps = [":metadata_chain_" + str(index - 1)] if index else [],
            tags = ["manual"],
        )
    analysis_test(name = name + "_metadata_chain", target = ":metadata_chain_31", impl = _chain_metadata)
    analysis_test(name = name + "_selection_errors", target = ":metadata_chain_31", impl = _selection_errors)
    for branch in ["a", "b"]:
        _group_contract(name = "metadata_duplicate_" + branch, projects = ["Leaf/Leaf.csproj"], tags = ["manual"])
    _group_contract(name = "metadata_duplicate_root", projects = ["App/App.csproj"], deps = [":metadata_duplicate_a", ":metadata_duplicate_b"], tags = ["manual"])
    _sync_scopes(name = "metadata_duplicate_sync", group = ":metadata_duplicate_root", tags = ["manual"])
    failure_test(name + "_metadata_duplicate_sync", ":metadata_duplicate_sync", "Project Leaf/Leaf.csproj belongs to both")

def _group_metadata(env, targets):
    group = targets.root[MSBuildGraphInfo].boundary.group.group
    leaf = targets.leaf[MSBuildGraphInfo].boundary.group.group
    env.expect.that_str(type(group.records)).equals("depset")
    env.expect.that_bool(hasattr(group, "groups") or hasattr(group, "owners") or hasattr(group, "scopes")).equals(False)
    records = {record.label: record for record in group.records.to_list()}
    env.expect.that_int(len(records)).equals(4)
    env.expect.that_bool(records[leaf.label] == leaf.records.to_list()[0]).equals(True)
    env.expect.that_collection([path for record in records.values() for path in record.projects]).contains_exactly(["Leaf/Leaf.csproj", "Left/Left.csproj", "Right/Right.csproj", "App/App.csproj"])
    env.expect.that_int(len(group_scopes(group))).equals(4)
    env.expect.that_bool(group.multiple_projects).equals(True)
    env.expect.that_bool(leaf.multiple_projects).equals(False)
    env.expect.that_str(type(targets.root[MSBuildGraphInfo].boundary.producers)).equals("depset")
    env.expect.that_int(len(targets.root[MSBuildGraphInfo].boundary.producers.to_list())).equals(4)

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
    boundary = targets.ordinary[MSBuildGraphInfo].boundary
    env.expect.that_collection(boundary.products.keys()).contains_exactly(["Consumer/Consumer.csproj"])
    ordinary = dict(boundary.product_rows.to_list())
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
    env.expect.that_int(len(build.argv)).equals(3 if unified else 4)
    data = request(target, ".graph-request.json")
    actual = {item["destination"]: item["source"] for item in data["inputs"] if item["destination"].startswith(".graph-refs/")}
    env.expect.that_dict(actual).contains_exactly(expected)
    env.expect.that_int(len([item for item in data["inputs"] if item["destination"].startswith(".graph-refs/")])).equals(len(expected))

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
    _group_contract(name = "product_consumer_contract", projects = ["Consumer/Consumer.csproj"], deps = [":product_root_contract"], tags = ["manual"])
    msbuild_graph(name = "product_executable_consumer", contract = ":product_consumer_contract", external_projects = [":product_root"], **common)
    failure_test(name + "_external_executable", ":product_executable_consumer", "Expected matching external library reference and symbols for App/App.csproj|net11.0")

    msbuild_graph_generated(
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
    analysis_test(name = name + "_group_metadata", targets = {"root": ":product_root", "leaf": ":product_leaf"}, impl = _group_metadata)
    for unified in [False, True]:
        analysis_test(
            name = name + "_compiler_staging_" + ("unified" if unified else "managed"),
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

_SOURCE_COMPILE = ["Source.cs", "Library.cs", "Group shared's file.cs"]
_SOURCE_CONTENT = ["App.csproj", "Library.csproj", "payload.txt"]
_SOURCE_BUILD = _SOURCE_CONTENT + ["Source.cs", "Group shared's file.cs"]

def _source_paths(names):
    return ["tests/analysis/" + name for name in names]

def _source_inputs(env, targets, unified):
    group = targets.contract[ProjectGroupInfo]
    source_set = group.source_set
    env.expect.that_collection(paths(group.closure_srcs)).contains_exactly(_source_paths(_SOURCE_COMPILE + _SOURCE_CONTENT))
    env.expect.that_collection(paths(source_set.content)).contains_exactly(_source_paths(_SOURCE_CONTENT))
    env.expect.that_collection(paths(source_set.build_files)).contains_exactly(_source_paths(_SOURCE_BUILD))
    env.expect.that_collection([file.path for file in source_set.own_compile]).contains_exactly(_source_paths(["Source.cs", "Group shared's file.cs"]))
    env.expect.that_collection([destination for source, destination in source_set.placeholders.to_list() if source == None]).contains_exactly(_source_paths(_SOURCE_COMPILE))
    scopes = group_scopes(group)
    env.expect.that_collection(paths(scopes[group.label].source_set.content)).contains_exactly(_source_paths(_SOURCE_CONTENT))
    selected = request(targets.root, ".selection.json").values()[0]
    env.expect.that_collection(selected["StagedSources"]).contains_exactly(_source_paths(_SOURCE_BUILD))
    build = action(targets.root, "MSBuildGraph")
    inputs = paths(build.inputs)
    env.expect.that_collection(inputs).contains_at_least(_source_paths(_SOURCE_BUILD))
    env.expect.that_collection(inputs).not_contains("tests/analysis/Library.cs")
    env.expect.that_int(len(build.argv)).equals(3 if unified else 4)
    data = request(targets.root, ".graph-request.json")
    actual = {item["destination"]: item["source"] for item in data["inputs"] if item["destination"].startswith("tests/analysis/")}
    env.expect.that_dict(actual).contains_exactly({path: path for path in _source_paths(_SOURCE_BUILD)})

def _restore_sources(env, targets, direct):
    restore = action(targets.restore, "MSBuildGraphRestore")
    inputs = paths(restore.inputs)
    env.expect.that_collection(inputs).contains_at_least(_source_paths(_SOURCE_CONTENT))
    for path in _source_paths(_SOURCE_COMPILE):
        env.expect.that_collection(inputs).not_contains(path)
    data = request(targets.restore, ".graph-request.json")
    placeholders = [item["destination"] for item in data["inputs"] if item["source"] == ""]
    env.expect.that_collection(placeholders).contains_exactly(_source_paths(_SOURCE_COMPILE))
    build = action(targets.build, "MSBuildGraph")
    env.expect.that_collection(paths(build.inputs)).contains_at_least(_source_paths(_SOURCE_BUILD))
    env.expect.that_collection(paths(build.inputs)).not_contains("tests/analysis/Library.cs")
    env.expect.that_str(build.env.get("RULES_MSBUILD_GRAPH_MANAGED_SDK", "")).equals("1")
    env.expect.that_bool("sandbox-action" in build.argv).equals(direct)
    if direct:
        env.expect.that_collection(build.argv).not_contains("tests/analysis/Group shared's file.cs")

def _source_tests(name):
    _group_contract(name = "source_leaf_contract", projects = ["Leaf/Leaf.csproj"], srcs = ["Library.csproj", "Library.cs"], shared_srcs = ["payload.txt"], tags = ["manual"])
    _group_contract(name = "source_root_contract", projects = ["App/App.csproj"], srcs = ["App.csproj", "Source.cs"], shared_srcs = ["Group shared's file.cs"], deps = [":source_leaf_contract"], compile_placeholders = True, tags = ["manual"])
    common = {"split_outputs": True, "output_layouts": [], "tags": ["manual"]}
    msbuild_graph(name = "source_leaf", contract = ":source_leaf_contract", runner = ":runner_payload", **common)
    msbuild_graph(name = "grouped_source_root", contract = ":source_root_contract", runner = ":runner_payload", external_projects = [":source_leaf"], **common)
    explicit = _SOURCE_CONTENT + _SOURCE_COMPILE
    for case, srcs in {"empty": [], "missing": explicit[1:], "extra": explicit + ["contract.json"]}.items():
        target = "source_" + case
        msbuild_graph(name = target, contract = ":source_root_contract", runner = ":runner_payload", external_projects = [":source_leaf"], srcs = srcs, **common)
        failure_test(name + "_" + target, ":" + target, "Group graph srcs must match the selected closure")
    msbuild_graph(name = "grouped_explicit_root", contract = ":source_root_contract", runner = ":runner_payload", external_projects = [":source_leaf"], srcs = explicit, **common)
    for unified in [False, True]:
        analysis_test(
            name = name + "_sources_" + ("unified" if unified else "managed"),
            targets = {"root": ":grouped_explicit_root" if unified else ":grouped_source_root", "contract": ":source_root_contract"},
            config_settings = {
                "//command_line_option:extra_toolchains": [str(Label(":native_launcher_unified_" + rid)) for rid in ["osx", "linux_arm64", "linux_x64"]] if unified else [],
                str(Label("//msbuild:native_helpers")): False,
            },
            impl = lambda env, targets, unified = unified: _source_inputs(env, targets, unified),
        )
    for direct in [False, True]:
        target = "source_" + ("direct" if direct else "cached")
        msbuild_graph(name = target, contract = ":source_root_contract", runner = ":osx_runner", external_projects = [":source_leaf"], cache_restore = False if direct else None, sandbox_inputs = direct, **common)
        analysis_test(
            name = name + "_sources_restore_" + ("direct" if direct else "staged"),
            targets = {"build": ":" + target, "restore": ":source_cached_restore"},
            config_settings = {
                "//command_line_option:extra_toolchains": [str(Label(":osx_toolchain"))],
                str(Label("//msbuild:native_helpers")): False,
            },
            impl = lambda env, targets, direct = direct: _restore_sources(env, targets, direct),
        )

def _managed_sdk_inputs(env, targets, managed):
    for step in [action(targets.graph, "MSBuildGraph"), action(targets.restore, "MSBuildGraphRestore")]:
        inputs = paths(step.inputs)
        env.expect.that_collection(inputs).contains("tests/analysis/sdk.txt")
        env.expect.that_bool("tests/analysis/templates/optional.txt" in inputs).equals(not managed)
        env.expect.that_bool("RULES_MSBUILD_GRAPH_MANAGED_SDK" in step.env).equals(managed)

def publication_tests(name):
    """Register default, selection and invalid producer contract controls.

    Args:
      name: Test name prefix.
    """
    _group_contract(name = "publication_contract", tags = ["manual"])
    _product_tests(name)
    _metadata_tests(name)
    _source_tests(name)
    for case, override in [("default", None), ("full", False), ("managed", True)]:
        target = "sdk_selection_" + case
        msbuild_graph(name = target, contract = ":product_leaf_contract", runner = ":osx_runner", managed_sdk = override, tags = ["manual"])
        analysis_test(
            name = name + "_" + target,
            targets = {"graph": ":" + target, "restore": ":" + target + "_restore"},
            config_settings = {"//command_line_option:extra_toolchains": [str(Label(":osx_toolchain"))]},
            impl = lambda env, targets, managed = override != False: _managed_sdk_inputs(env, targets, managed),
        )
    _group_contract(name = "publication_locked_contract", package_lock = ":package_lock", tags = ["manual"])
    common = {"contract": ":publication_contract", "runner": ":runner_payload", "split_outputs": True, "tags": ["manual"]}
    graph_output_selection_tests(name, graphs = {"none": ":publication_none", "app": ":publication_application", "library": ":publication_library"})
    for case, attrs, directories in [
        ("default", {"split_outputs": None}, _DIRECTORIES),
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
