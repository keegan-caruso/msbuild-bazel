"""Project output layout selection through the public graph macro."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild:defs.bzl", "MSBuildGraphInfo", "MSBuildPackageLockInfo", "msbuild_contract", "msbuild_package_lock", "msbuild_project_group")
load("//msbuild:graph.bzl", "msbuild_graph_generated")
load("//msbuild:groups.bzl", "ProjectGroupContractsInfo", "ProjectGroupInfo")

# Exercise the production metadata factory and the Sync boundary directly.
# buildifier: disable=bzl-visibility
load("//msbuild/private:group_metadata.bzl", "declare_group", "group_scopes", "group_selection_errors")
load("//msbuild/testing:defs.bzl", "msbuild_graph")
load(":graph_output_selection.bzl", "graph_output_selection_tests")
load(":helpers.bzl", "action", "action_names", "assert_env", "assert_inputs", "failure_cases", "failure_test", "paths", "platform_config", "request")

_PROJECTS = ["App/App.csproj", "Library/Library.csproj"]
_DIRECTORIES = ["App/bin/Release/net11.0", "Library/bin/Release/net11.0"]

def _group_contract_impl(ctx):
    # Supply contract metadata without running Sync or requiring root-package
    # source fixtures. The production selector validates these same providers.
    tc = ctx.toolchains["//msbuild:toolchain_type"]
    sources = ctx.files.srcs
    dependencies = [dep[ProjectGroupInfo] for dep in ctx.attr.deps]
    metadata = {
        path: struct(frameworks = ("net11.0",), assembly = path.split("/")[-1].rpartition(".")[0] + ".dll", kind = "Exe" if path.startswith("App/") else "Library")
        for path in ctx.attr.projects
    }
    group = ProjectGroupInfo(**declare_group(ctx, metadata, sources, ctx.files.shared_srcs, [file.path for file in ctx.files.srcs], [file.path for file in ctx.files.shared_srcs], dependencies))
    scopes = group_scopes([group])
    return [
        DefaultInfo(files = depset([ctx.file.contract])),
        group,
        ProjectGroupContractsInfo(
            label = ctx.label,
            group = group,
            groups = (group,),
            contracts = {label: ctx.file.contract for label in scopes},
            plans = {label: scope.plan for label, scope in scopes.items()},
            selection_errors = group_selection_errors(scopes),
            configuration = ctx.attr.configuration,
            framework = ctx.attr.framework,
            evaluation_inputs = struct(mappings = ctx.file.mappings),
            dotnet = tc.dotnet,
            sdk = tc.sdk,
            sdk_identity = tc.sdk_identity,
            sdk_version = tc.sdk_version,
            package_lock = ctx.attr.package_lock,
            restore_sources_only = True,
            restore_mode = "partition_cached",
            qualification_mode = ctx.attr.qualification_mode,
            sandbox_layout = False,
        ),
    ]

_group_contract = rule(
    implementation = _group_contract_impl,
    attrs = {
        "contract": attr.label(default = ":contract.json", allow_single_file = True),
        "srcs": attr.label_list(default = [":App.csproj", ":Library.csproj"], allow_files = True),
        "shared_srcs": attr.label_list(allow_files = True),
        "qualification_mode": attr.string(default = "none"),
        "package_lock": attr.label(providers = [MSBuildPackageLockInfo]),
        "projects": attr.string_list(default = _PROJECTS),
        "deps": attr.label_list(providers = [ProjectGroupInfo]),
        "configuration": attr.string(default = "Release"),
        "framework": attr.string(),
        "mappings": attr.label(allow_single_file = True),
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
    env.expect.that_collection([owner[0] for owner, _, _ in graph.boundary.runtime_files.to_list()]).contains_exactly(_PROJECTS)
    files = []
    for project, directory, assembly in zip(_PROJECTS, _DIRECTORIES, ["App", "Library"]):
        files.extend([directory + "/" + assembly + suffix for suffix in [".dll", ".pdb"]])
        files.append(project.rsplit("/", 1)[0] + "/obj/Release/net11.0/ref/" + assembly + ".dll")
        product = graph.boundary.products[project]
        env.expect.that_bool(product.runtime.layout_omitted).equals(directory not in directories)
        env.expect.that_bool(product.runtime.index != None).equals(directory in directories)
        env.expect.that_bool(plan["GroupedOutputs"][directory] == [directory + "/" + assembly + suffix for suffix in [".dll", ".pdb"]]).equals(True)
    env.expect.that_collection(plan["Files"]).contains_exactly(files)
    env.expect.that_collection(plan["References"]).contains_exactly([_DIRECTORIES[0] + "/App.dll", _DIRECTORIES[1] + "/Library.dll"])
    env.expect.that_collection(graph.artifacts.trees.keys()).contains_exactly(directories)
    env.expect.that_collection(graph.artifacts.indexes.keys()).contains_exactly(directories)
    outputs = paths(action(target).outputs)
    root = "tests/analysis/" + target.label.name + ".graph/"
    env.expect.that_collection([path for path in outputs if path.startswith(root + "extras/")]).contains_exactly([root + "extras/" + directory for directory in directories])
    env.expect.that_collection([path for path in outputs if path.startswith(root + "copies/")]).contains_exactly([root + "copies/" + directory + ".json" for directory in directories])
    env.expect.that_collection(paths(target[OutputGroupInfo].workspace)).has_size(1 if workspace else 0)
    env.expect.that_bool("MSBuildGraphWorkspace" in action_names(target)).equals(workspace)

def _sync_scope_probe(ctx):
    # Exercise grouped ownership validation without a real SDK.
    scopes = group_scopes([target[ProjectGroupInfo] for target in ctx.attr.groups])
    return [DefaultInfo(files = depset([scope.plan for scope in scopes.values()]))]

_sync_scopes = rule(
    implementation = _sync_scope_probe,
    attrs = {"groups": attr.label_list(providers = [ProjectGroupInfo])},
)

def _chain_metadata(env, target):
    group = target[ProjectGroupInfo]
    scopes = group_scopes([group])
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
            (path, struct(assembly = assembly, frameworks = ("net11.0",), kind = kind))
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

def _framework_products(env, target):
    graph = target[MSBuildGraphInfo]
    env.expect.that_collection(graph.projects.keys()).contains_exactly([
        "tests/analysis/App/App.csproj|net11.0",
        "tests/analysis/Library/Library.csproj|net10.0",
        "tests/analysis/Library/Library.csproj|net11.0",
    ])
    env.expect.that_collection(request(target, ".publication.json")["Files"]).contains_exactly([
        "tests/analysis/" + assembly + "/" + path
        for framework, assembly in [("net11.0", "App"), ("net10.0", "Library"), ("net11.0", "Library")]
        for path in [
            "bin/Release/" + framework + "/" + assembly + ".dll",
            "bin/Release/" + framework + "/" + assembly + ".pdb",
            "obj/Release/" + framework + "/ref/" + assembly + ".dll",
        ]
    ])

def _sync_inventories(env, targets):
    plain = targets.plain[ProjectGroupContractsInfo]
    env.expect.that_str(plain.qualification_mode).equals("membership")
    for target, default in [(targets.with_default, Label(":sync_empty")), (targets.additional, None)]:
        contract = target[ProjectGroupContractsInfo]
        env.expect.that_str(contract.qualification_mode).equals("full")
        env.expect.that_bool(contract.restore_sources_only).equals(False)
        env.expect.that_bool((contract.package_lock.label if contract.package_lock else None) == default).equals(True)
        env.expect.that_collection(contract.evaluation_inputs.package_locks).contains_exactly([Label(":package_lock")])
        manifest = request(target, ".sync-inputs.json")
        env.expect.that_bool(manifest["packageLock"] == (str(default) if default else None)).equals(True)
        inventories = {lock["label"]: lock["packages"] for lock in manifest["packageLocks"]}
        expected = {str(Label(":package_lock")): ["fixture/1.0.0"]}
        if default:
            expected[str(default)] = []
        env.expect.that_dict(inventories).contains_exactly(expected)
        argv = env.expect.that_collection(action(target, "MSBuildSyncPrepare").argv)
        argv.contains_at_least(["--inputs", "--stage", "--resolve-references"])
        argv.not_contains("--infer-references")
        argv.not_contains("-")

def _framework_tests(name):
    msbuild_project_group(
        name = "mixed_extension_group",
        projects = ["tests/analysis/Mixed.FsProj"],
        srcs = ["Mixed.FsProj"],
        framework = "net11.0",
        tags = ["manual"],
    )
    analysis_test(
        name = name + "_mixed_extension_group",
        target = ":mixed_extension_group",
        impl = lambda env, target: env.expect.that_collection(target[ProjectGroupInfo].extensions.keys()).contains_exactly(["fsproj"]),
    )
    library = "tests/analysis/Library/Library.csproj"
    app = "tests/analysis/App/App.csproj"
    common = dict(projects = [library, app], srcs = ["Library/Library.csproj", "App/App.csproj"], tags = ["manual"])
    msbuild_project_group(
        name = "framework_group",
        framework = "net11.0",
        project_frameworks = {library: ["net10.0", "net11.0"]},
        executable_projects = [app],
        **common,
    )
    msbuild_contract(name = "framework_contract", group = ":framework_group", tags = ["manual"])
    msbuild_package_lock(name = "sync_empty", tags = ["manual"])
    msbuild_contract(name = "sync_with_default", group = ":framework_group", package_lock = ":sync_empty", package_locks = [":package_lock"], tags = ["manual"])
    msbuild_contract(name = "sync_additional", group = ":framework_group", package_locks = [":package_lock"], tags = ["manual"])
    analysis_test(
        name = name + "_sync_inventories",
        targets = {"plain": ":framework_contract", "with_default": ":sync_with_default", "additional": ":sync_additional"},
        impl = _sync_inventories,
    )
    msbuild_graph(name = "multi_framework_graph", contract = ":framework_contract", runner = ":runner_payload", split_outputs = True, tags = ["manual"])
    analysis_test(name = name + "_group_frameworks", target = ":multi_framework_graph", impl = _framework_products)
    msbuild_graph(name = "forced_multi_framework", contract = ":framework_contract", runner = ":osx_runner", cache_restore = True, tags = ["manual"])
    failure_test(name + "_forced_multi_framework", ":forced_multi_framework", "cache_restore requires single-framework C# groups", platform_config(toolchains = [":osx_toolchain"]))
    for case, attrs, error in [
        ("mixed", dict(framework = "net11.0", frameworks = ["net11.0"]), "Specify only one of framework or frameworks"),
        ("duplicate", dict(frameworks = ["net11.0", "NET11.0"]), "Expected distinct target frameworks"),
        ("missing", dict(project_frameworks = {library: ["net11.0"]}), "Expected distinct target frameworks"),
        ("foreign", dict(project_frameworks = {"Other.csproj": ["net11.0"]}), "Group output metadata must name an owned project"),
        ("custom", dict(frameworks = ["net10.0", "net11.0"], output_paths = {library: "custom"}), "output_paths requires a single target framework"),
    ]:
        target = "framework_group_" + case
        msbuild_project_group(name = target, **(common | attrs))
        failure_test(name + "_" + target, ":" + target, error)

def _metadata_tests(name):
    for index in range(32):
        _group_contract(
            name = "metadata_chain_" + str(index),
            projects = ["Chain%d/Chain%d.csproj" % (index, index)],
            deps = [":metadata_chain_" + str(index - 1)] if index else [],
            tags = ["manual"],
        )
    analysis_test(name = name + "_metadata_chain", target = ":metadata_chain_31", impl = _chain_metadata)
    _sync_scopes(name = "metadata_roots", groups = [":product_left_contract", ":product_right_contract"], tags = ["manual"])
    analysis_test(
        name = name + "_shared_scopes",
        target = ":metadata_roots",
        impl = lambda env, target: env.expect.that_collection(paths(target[DefaultInfo].files)).contains_exactly([
            "tests/analysis/product_" + group + "_contract.groups.json"
            for group in ["leaf", "left", "right"]
        ]),
    )
    analysis_test(name = name + "_selection_errors", target = ":metadata_chain_31", impl = _selection_errors)
    for branch in ["a", "b"]:
        _group_contract(name = "metadata_duplicate_" + branch, projects = ["Leaf/Leaf.csproj"], tags = ["manual"])
    _group_contract(name = "metadata_duplicate_root", projects = ["App/App.csproj"], deps = [":metadata_duplicate_a", ":metadata_duplicate_b"], tags = ["manual"])
    _sync_scopes(name = "metadata_duplicate_sync", groups = [":metadata_duplicate_root"], tags = ["manual"])
    _sync_scopes(name = "metadata_duplicate_roots", groups = [":metadata_duplicate_a", ":metadata_duplicate_b"], tags = ["manual"])
    failure_test(name + "_metadata_duplicate_roots", ":metadata_duplicate_roots", "Project Leaf/Leaf.csproj belongs to both")
    failure_test(name + "_metadata_duplicate_sync", ":metadata_duplicate_sync", "Project Leaf/Leaf.csproj belongs to both")

_DIAMOND_PROJECTS = ["Leaf/Leaf.csproj", "Left/Left.csproj", "Right/Right.csproj", "App/App.csproj"]

def _group_metadata(env, targets):
    group = targets.root[MSBuildGraphInfo].boundary.group.group
    leaf = targets.leaf[MSBuildGraphInfo].boundary.group.group
    env.expect.that_str(type(group.records)).equals("depset")
    env.expect.that_bool(hasattr(group, "groups") or hasattr(group, "owners") or hasattr(group, "scopes")).equals(False)
    records = {record.label: record for record in group.records.to_list()}
    env.expect.that_int(len(records)).equals(4)
    env.expect.that_bool(records[leaf.label] == leaf.records.to_list()[0]).equals(True)
    env.expect.that_collection([path for record in records.values() for path in record.projects]).contains_exactly(_DIAMOND_PROJECTS)
    env.expect.that_int(len(group_scopes([group]))).equals(4)
    env.expect.that_bool(group.multiple_projects).equals(True)
    env.expect.that_bool(leaf.multiple_projects).equals(False)
    env.expect.that_str(type(targets.root[MSBuildGraphInfo].boundary.producers)).equals("depset")
    env.expect.that_int(len(targets.root[MSBuildGraphInfo].boundary.producers.to_list())).equals(4)

def _shared_products(env, targets):
    root = targets.root[MSBuildGraphInfo].boundary
    runtime = root.runtime_files
    env.expect.that_collection([owner[0] for owner, _, _ in runtime.to_list()]).contains_exactly(_DIAMOND_PROJECTS)
    env.expect.that_collection(paths(root.runtime_inputs_files)).contains_exactly([
        file.short_path
        for _, dll, pdb in runtime.to_list()
        for file in [dll, pdb]
    ])
    leaf_plan = request(targets.leaf, ".publication.json")
    env.expect.that_bool("GroupedOutputs" in leaf_plan).equals(False)
    env.expect.that_dict(leaf_plan["Copies"]).contains_exactly({})
    rows = root.product_rows
    env.expect.that_str(type(rows)).equals("depset")
    env.expect.that_collection([path for path, _ in rows.to_list()]).contains_exactly(_DIAMOND_PROJECTS)
    products = dict(rows.to_list())
    leaf = targets.leaf[MSBuildGraphInfo].boundary.products["Leaf/Leaf.csproj"]
    env.expect.that_collection(root.products.keys()).contains_exactly(["App/App.csproj"])
    env.expect.that_collection(paths(root.compiler_files)).contains_exactly([
        file.short_path
        for _, product in rows.to_list()
        for file in [product.compile.reference, product.compile.dependencies]
        if file
    ])
    staging = root.compiler_staging
    env.expect.that_str(type(staging)).equals("depset")
    env.expect.that_int(len(staging.to_list())).equals(7)
    env.expect.that_bool(products["Leaf/Leaf.csproj"] == leaf).equals(True)
    inputs = paths(action(targets.root).inputs)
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
    env.expect.that_collection(paths(action(targets.ordinary).inputs)).contains(leaf.compile.reference.short_path)

def _compiler_staging(env, target):
    build = action(target)
    products = dict(target[MSBuildGraphInfo].boundary.product_rows.to_list())
    expected = {}
    for project in ["Leaf", "Left", "Right"]:
        product = products[project + "/" + project + ".csproj"]
        destination = ".graph-refs/" + project + "/bin/Release/net11.0/" + project + ".dll"
        expected[destination] = product.compile.reference.path
        if product.compile.dependencies:
            expected[destination + ".references.json"] = product.compile.dependencies.path
    env.expect.that_int(len(build.argv)).equals(4)
    data = request(target, ".graph-request.json")
    actual = {item["destination"]: item["source"] for item in data["inputs"] if item["destination"].startswith(".graph-refs/")}
    env.expect.that_dict(actual).contains_exactly(expected)
    env.expect.that_int(len([item for item in data["inputs"] if item["destination"].startswith(".graph-refs/")])).equals(len(expected))

def ordinary_consumer(name, producer):
    """Declare the ungrouped graph consuming an external Leaf build."""
    msbuild_graph_generated(
        name = name,
        contract = "contract.json",
        runner = ":runner_payload",
        split_outputs = True,
        srcs = ["App.csproj"],
        entry_projects = ["Consumer/Consumer.csproj"],
        project_references = {"Consumer/Consumer.csproj": ["Leaf/Leaf.csproj"], "Leaf/Leaf.csproj": []},
        project_inputs = {"Consumer/Consumer.csproj": [], "Leaf/Leaf.csproj": []},
        external_projects = [producer],
        project_outputs = {"Consumer/Consumer.csproj|net11.0": ["consumer", "Consumer.dll", "Library"], "Leaf/Leaf.csproj|net11.0": ["Leaf/bin/Release/net11.0", "Leaf.dll", "Library"]},
        project_artifacts = {"Consumer/Consumer.csproj|net11.0": ["consumer/ref/Consumer.dll", "consumer/Consumer.pdb"], "Leaf/Leaf.csproj|net11.0": ["Leaf/obj/Release/net11.0/ref/Leaf.dll", "Leaf/bin/Release/net11.0/Leaf.pdb"]},
        tags = ["manual"],
    )

def _executable_consumer(env, targets):
    app = targets.producer[MSBuildGraphInfo].boundary.products["App/App.csproj"]
    assert_inputs(env, targets.consumer, [
        app.compile.reference.short_path,
        app.compile.dependencies.short_path,
    ], [
        app.runtime.implementation.short_path,
        app.runtime.symbols.short_path,
    ])

def _product_tests(name):
    common = {"runner": ":runner_payload", "split_outputs": True, "output_layouts": [], "tags": ["manual"]}
    for group, project, dependencies in [
        ("leaf", "Leaf", []),
        ("left", "Left", [":product_leaf"]),
        ("right", "Right", [":product_leaf"]),
        ("root", "App", [":product_left", ":product_right"]),
        ("consumer", "Consumer", [":product_root"]),
    ]:
        contract = "product_" + group + "_contract"
        _group_contract(name = contract, projects = [project + "/" + project + ".csproj"], deps = [dep + "_contract" for dep in dependencies], tags = ["manual"])
        target = "product_executable_consumer" if group == "consumer" else "product_" + group
        attrs = {"external_projects": dependencies} if dependencies else {}
        msbuild_graph(name = target, contract = ":" + contract, **(common | attrs))
    msbuild_graph(name = "product_other_leaf", contract = ":product_leaf_contract", **common)
    msbuild_graph(name = "product_other_left", contract = ":product_left_contract", external_projects = [":product_leaf"], **common)
    msbuild_graph(name = "product_conflicting_right", contract = ":product_right_contract", external_projects = [":product_other_leaf"], **common)
    analysis_test(name = name + "_external_executable", targets = {"producer": ":product_root", "consumer": ":product_executable_consumer"}, impl = _executable_consumer)

    ordinary_consumer("product_ordinary", ":product_leaf")
    analysis_test(name = name + "_shared_products", targets = {"root": ":product_root", "leaf": ":product_leaf", "ordinary": ":product_ordinary"}, impl = _shared_products)
    analysis_test(name = name + "_group_metadata", targets = {"root": ":product_root", "leaf": ":product_leaf"}, impl = _group_metadata)
    analysis_test(name = name + "_compiler_staging", impl = _compiler_staging, target = ":product_root")
    for case, deps, message in [
        ("conflict", [":product_left", ":product_conflicting_right"], "Multiple producers for external project: Leaf/Leaf.csproj"),
        ("missing", [":product_left"], "Missing direct external project group builds:"),
        ("unexpected", [":product_leaf", ":product_right"], "Unexpected or duplicate direct external project group:"),
        ("duplicate", [":product_left", ":product_other_left", ":product_right"], "Unexpected or duplicate direct external project group:"),
    ]:
        msbuild_graph(name = "product_" + case, contract = ":product_root_contract", external_projects = deps, **common)
        failure_test(name + "_products_" + case, ":product_" + case, message)
    for case, options, message in [
        ("configuration", {"configuration": "Debug"}, "matching configuration"),
        ("framework", {"framework": "net11.0"}, "matching framework"),
        ("lock", {"package_lock": ":package_lock"}, "matching package lock"),
        ("mappings", {"mappings": ":contract.json"}, "matching Sync evaluation inputs"),
    ]:
        target = "product_" + case
        _group_contract(name = target + "_contract", projects = ["Left/Left.csproj"], deps = [":product_leaf_contract"], tags = ["manual"], **options)
        msbuild_graph(name = target, contract = ":" + target + "_contract", external_projects = [":product_leaf"], **common)
        failure_test(name + "_products_" + case, ":" + target, message)

_SOURCE_COMPILE = ["Source.cs", "Library.cs", "Group shared's file.cs"]
_SOURCE_CONTENT = ["App.csproj", "Library.csproj", "payload.txt"]
_SOURCE_BUILD = _SOURCE_CONTENT + ["Source.cs", "Group shared's file.cs"]

def _source_paths(names):
    return ["tests/analysis/" + name for name in names]

def _source_inputs(env, targets):
    group = targets.contract[ProjectGroupInfo]
    source_set = group.source_set
    env.expect.that_collection(paths(group.closure_srcs)).contains_exactly(_source_paths(_SOURCE_COMPILE + _SOURCE_CONTENT))
    env.expect.that_collection(paths(source_set.content)).contains_exactly(_source_paths(_SOURCE_CONTENT))
    env.expect.that_collection(paths(source_set.build_files)).contains_exactly(_source_paths(_SOURCE_BUILD))
    env.expect.that_collection([file.path for file in source_set.own_compile]).contains_exactly(_source_paths(["Source.cs", "Group shared's file.cs"]))
    env.expect.that_collection([destination for source, destination in source_set.placeholders.to_list() if source == None]).contains_exactly(_source_paths(_SOURCE_COMPILE))
    scopes = group_scopes([group])
    env.expect.that_collection(paths(scopes[group.label].source_set.content)).contains_exactly(_source_paths(_SOURCE_CONTENT))
    selected = request(targets.root, ".selection.json").values()[0]
    env.expect.that_collection(selected["StagedSources"]).contains_exactly(_source_paths(_SOURCE_BUILD))
    build = assert_inputs(env, targets.root, _source_paths(_SOURCE_BUILD), ["tests/analysis/Library.cs"])
    env.expect.that_int(len(build.argv)).equals(4)
    data = request(targets.root, ".graph-request.json")
    actual = {item["destination"]: item["source"] for item in data["inputs"] if item["destination"].startswith("tests/analysis/")}
    env.expect.that_dict(actual).contains_exactly({path: path for path in _source_paths(_SOURCE_BUILD)})

def _restore_sources(env, targets, direct):
    assert_inputs(env, targets.restore, _source_paths(_SOURCE_CONTENT), _source_paths(_SOURCE_COMPILE), "MSBuildGraphRestore")
    data = request(targets.restore, ".graph-request.json")
    placeholders = [item["destination"] for item in data["inputs"] if item["source"] == ""]
    env.expect.that_collection(placeholders).contains_exactly(_source_paths(_SOURCE_COMPILE))
    build = assert_inputs(env, targets.build, _source_paths(_SOURCE_BUILD), ["tests/analysis/Library.cs"])
    env.expect.that_str(build.env.get("RULES_MSBUILD_GRAPH_MANAGED_SDK", "")).equals("1")
    env.expect.that_bool("sandbox-action" in build.argv).equals(direct)
    if direct:
        env.expect.that_collection(build.argv).not_contains("tests/analysis/Group shared's file.cs")

def _source_tests(name):
    _group_contract(name = "source_leaf_contract", projects = ["Leaf/Leaf.csproj"], srcs = ["Library.csproj", "Library.cs"], shared_srcs = ["payload.txt"], tags = ["manual"])
    _group_contract(name = "source_root_contract", projects = ["App/App.csproj"], srcs = ["App.csproj", "Source.cs"], shared_srcs = ["Group shared's file.cs"], deps = [":source_leaf_contract"], qualification_mode = "membership", tags = ["manual"])
    common = {"split_outputs": True, "output_layouts": [], "tags": ["manual"]}
    msbuild_graph(name = "source_leaf", contract = ":source_leaf_contract", runner = ":runner_payload", **common)
    root = dict(common, contract = ":source_root_contract", runner = ":runner_payload", external_projects = [":source_leaf"])
    msbuild_graph(name = "grouped_source_root", **root)
    for case, srcs in {"empty": [], "matching": _SOURCE_CONTENT + _SOURCE_COMPILE}.items():
        target = "source_" + case
        msbuild_graph(name = target, srcs = srcs, **root)
        failure_test(name + "_" + target, ":" + target, "Group graph inherits srcs from Sync")
    analysis_test(
        name = name + "_sources",
        impl = _source_inputs,
        targets = {"root": ":grouped_source_root", "contract": ":source_root_contract"},
    )
    for direct in [False, True]:
        target = "source_" + ("direct" if direct else "cached")
        msbuild_graph(name = target, cache_restore = False if direct else None, sandbox_inputs = direct, **dict(root, runner = ":osx_runner"))
        analysis_test(
            name = name + "_sources_restore_" + ("direct" if direct else "staged"),
            targets = {"build": ":" + target, "restore": ":source_cached_restore"},
            config_settings = platform_config(toolchains = [":osx_toolchain"]),
            impl = lambda env, targets, direct = direct: _restore_sources(env, targets, direct),
        )

    # The synthetic contract does not qualify its layout for direct reads.
    msbuild_graph(name = "source_ineligible", cache_restore = True, **dict(root, runner = ":osx_runner"))
    analysis_test(
        name = name + "_sources_ineligible_layout",
        targets = {"build": ":source_ineligible", "restore": ":source_ineligible_restore"},
        config_settings = platform_config(toolchains = [":osx_toolchain"]) | {str(Label("//msbuild:sandbox_inputs")): True},
        impl = lambda env, targets: _restore_sources(env, targets, False),
    )

def _managed_sdk_inputs(env, targets, managed):
    for step in [action(targets.graph, "MSBuildGraph"), action(targets.restore, "MSBuildGraphRestore")]:
        inputs = paths(step.inputs)
        env.expect.that_collection(inputs).contains("tests/analysis/sdk.txt")
        env.expect.that_bool("tests/analysis/templates/optional.txt" in inputs).equals(not managed)
        env.expect.that_bool("RULES_MSBUILD_GRAPH_MANAGED_SDK" in step.env).equals(managed)

def _language_inputs(env, targets, whole):
    env.expect.that_collection(action_names(targets.restore)).not_contains("MSBuildGraphRestore")
    step = assert_inputs(env, targets.graph, ["tests/analysis/sdk.txt", "tests/analysis/templates/optional.txt"])
    assert_env(env, step, {}, absent = ["RULES_MSBUILD_GRAPH_MANAGED_SDK"])
    inputs = paths(step.inputs)
    env.expect.that_bool("tests/analysis/Library.cs" in inputs).equals(whole)
    env.expect.that_bool("tests/analysis/contract.json" in inputs).equals(whole)

def _language_tests(name):
    for extension, lock in [("fsproj", None), ("vbproj", None), ("vbproj", ":package_lock")]:
        leaf = "language_" + extension + ("_locked" if lock else "")
        root = leaf + "_consumer"
        _group_contract(name = leaf + "_contract", projects = ["Library/Library." + extension], srcs = ["Library.cs"], package_lock = lock, tags = ["manual"])
        _group_contract(name = root + "_contract", projects = ["App/App.csproj"], srcs = ["Source.cs"], package_lock = lock, deps = [":" + leaf + "_contract"], tags = ["manual"])
        for target, deps in [(leaf, []), (root, [":" + leaf])]:
            msbuild_graph(name = target, contract = ":" + target + "_contract", runner = ":osx_runner", external_projects = deps, split_outputs = True, tags = ["manual"])
        analysis_test(
            name = name + "_" + root,
            targets = {"graph": ":" + root, "restore": ":" + root + "_restore"},
            config_settings = {"//command_line_option:extra_toolchains": [str(Label(":osx_toolchain"))]},
            impl = lambda env, targets, whole = extension == "fsproj" or bool(lock): _language_inputs(env, targets, whole),
        )

def publication_tests(name):
    """Register default, selection and invalid producer contract controls.

    Args:
      name: Test name prefix.
    """
    _group_contract(name = "publication_contract", tags = ["manual"])
    _product_tests(name)
    _framework_tests(name)
    _metadata_tests(name)
    _source_tests(name)
    _language_tests(name)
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
    failure_cases(name + "_output_layouts", msbuild_graph, common, [
        ("duplicate", {"output_layouts": [_PROJECTS[0], _PROJECTS[0]]}, "Duplicate project in output_layouts: " + _PROJECTS[0]),
        ("unknown", {"output_layouts": ["Missing/Missing.csproj"]}, "output_layouts requires an owned project path: Missing/Missing.csproj"),
        ("unsafe", {"output_layouts": ["../App/App.csproj"]}, "output_layouts requires an owned project path: ../App/App.csproj"),
        ("unsplit", {"split_outputs": False, "output_layouts": []}, "output_layouts requires split_outputs on a grouped Build"),
        ("publish", {"target": "Publish", "output_layouts": []}, "output_layouts requires split_outputs on a grouped Build"),
        ("ordinary", {"contract": "contract.json", "srcs": ["App.csproj"], "output_layouts": []}, "output_layouts requires split_outputs on a grouped Build"),
    ], prefix = "publication_")
