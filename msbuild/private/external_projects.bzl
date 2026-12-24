"""Select a project's build closure and bind already-built project references."""

ProjectReferencesInfo = provider(
    "Synchronized project dependencies, without build actions or source files.",
    fields = {"project": "Project path", "edges": "Transitive depset of (path, direct references) pairs"},
)

def _references(ctx):
    children = [dep[ProjectReferencesInfo] for dep in ctx.attr.deps]
    row = (ctx.attr.project, tuple([child.project for child in children]))
    return [ProjectReferencesInfo(
        project = ctx.attr.project,
        edges = depset([row], transitive = [child.edges for child in children]),
    )]

_project_references = rule(
    implementation = _references,
    attrs = {
        "project": attr.string(mandatory = True),
        "deps": attr.label_list(providers = [ProjectReferencesInfo]),
    },
)

def declare_project_references(name, references):
    """Declare one private metadata target per project, shared by all partitions.

    Args:
      name: Graph name.
      references: Direct project references from ProjectSync.

    Returns:
      Labels indexed by project path.
    """
    prefix = name + "__projects/"
    labels = {path: ":" + prefix + path for path in references}
    for project, children in references.items():
        for child in children:
            if child not in labels:
                fail("Unknown synchronized project: " + child)
        _project_references(
            name = prefix + project,
            project = project,
            deps = [labels[child] for child in children],
            tags = ["manual"],
            visibility = ["//visibility:private"],
        )
    return labels

def _selection(ctx, entries, reachable, external):
    # A single downstream consumer can reconstruct indirect runtime edges
    # from its producers' assembly reference tables when every producer with
    # children and every indirect dependency exposes a reference assembly.
    artifacts_by_project = {
        key.split("|")[0]: ctx.attr.project_artifacts[key][0]
        for key in ctx.attr.project_outputs
        if key.split("|")[0] in external
    }
    indirect = ctx.attr.reference_inputs and len(reachable) == len(external) + 1 and all([
        bool(artifacts_by_project.get(path)) and bool(artifacts_by_project.get(child))
        for path in external
        for child in reachable[path]
    ])

    bindings = {}
    for key, value in ctx.attr.project_outputs.items():
        project, framework = key.split("|")
        if project in external:
            directory, assembly, _kind = value
            reference, symbols = ctx.attr.project_artifacts[key]
            resolve = ctx.attr.resolve_external_dependencies and bool(reachable[project])
            bindings[project] = {"Framework": framework, "Implementation": directory + "/" + assembly, "Reference": reference, "Symbols": symbols, "ResolveDependencies": resolve, "ReferenceOnly": resolve and indirect}
    return {"Entries": entries, "Projects": sorted(reachable), "ExternalProjects": bindings}

def _write_contracts(ctx, runner, tc, plans):
    plan = ctx.actions.declare_file(ctx.label.name + ".selection.json")
    ctx.actions.write(plan, json.encode({file.path: selection for file, selection in plans.items()}))
    ctx.actions.run(
        executable = tc.dotnet,
        arguments = ["exec", runner.path + "/GraphBuild.dll", "select", ctx.file.contract.path, plan.path],
        inputs = depset([runner, ctx.file.contract, plan], transitive = [tc.runtime]),
        outputs = plans.keys(),
        mnemonic = "MSBuildGraphContract",
    )

PartitionContractsInfo = provider("Selected contracts by partition target.", fields = ["files", "bindings"])

def _contracts(ctx):
    roots = {root[ProjectReferencesInfo].project: root[ProjectReferencesInfo].edges for root in ctx.attr.project_roots}
    plans = {}
    files = {}
    for name, entries in ctx.attr.entries.items():
        reachable = dict(depset(transitive = [roots[path] for path in entries]).to_list())
        external = {path: True for path in reachable if path not in ctx.attr.owners[name]}
        file = ctx.actions.declare_file(name + ".contract.json")
        files[name] = file
        plans[file] = _selection(ctx, entries, reachable, external)
    _write_contracts(ctx, ctx.file.runner, ctx.toolchains["//msbuild:toolchain_type"], plans)
    return [PartitionContractsInfo(files = files, bindings = {name: plans[file]["ExternalProjects"] for name, file in files.items()})]

partition_contracts = rule(
    implementation = _contracts,
    attrs = {
        "contract": attr.label(allow_single_file = [".json"], mandatory = True),
        "runner": attr.label(allow_single_file = True, cfg = "exec", mandatory = True),
        "entries": attr.string_list_dict(),
        "owners": attr.string_list_dict(),
        "project_roots": attr.label_list(providers = [ProjectReferencesInfo]),
        "project_outputs": attr.string_list_dict(),
        "project_artifacts": attr.string_list_dict(),
        "reference_inputs": attr.bool(),
        "resolve_external_dependencies": attr.bool(),
    },
    toolchains = ["//msbuild:toolchain_type"],
)

def select_projects(ctx, graphs, runner, tc, linux_stable_paths = False):
    """Bind reachable producer products and project the synchronized contract.

    Args:
      ctx: Graph action context.
      graphs: External MSBuildGraphInfo providers.
      runner: GraphBuild tool directory.
      tc: Execution toolchain.
      linux_stable_paths: Whether Bubblewrap stable paths are active on this exec platform.

    Returns:
      The selected Build inputs, outputs and external product bindings.
    """
    entries = ctx.attr.entry_projects
    if not entries:
        if graphs:
            fail("External projects require entry_projects")
        return None
    if not ctx.attr.split_outputs or ctx.attr.target != "Build" or ctx.attr.restore or ctx.attr.retain_intermediates:
        fail("Project selection requires split_outputs on Build with fresh Restore and no intermediate export")
    stable_partition = linux_stable_paths and ctx.attr.partition_contracts
    if ctx.attr.bindings or ctx.attr.input_paths or ctx.attr.packages or (ctx.attr.package_lock and not (ctx.attr.cache_restore or stable_partition)):
        fail("Project selection requires plain synchronized SDK projects")

    # Materialize once where the action needs a flat contract and input map.
    edges = depset(transitive = [root[ProjectReferencesInfo].edges for root in ctx.attr.project_roots])
    reachable = dict(edges.to_list())
    for entry in entries:
        if entry not in reachable:
            fail("Unknown synchronized project: " + entry)
    external = {}
    for graph in graphs:
        if not graph.boundary or graph.boundary.contract != ctx.file.contract or graph.dotnet != tc.dotnet:
            fail("External projects must use the same synchronized contract and SDK")
        used = False
        for path, product in graph.boundary.products.items():
            if path not in reachable:
                continue
            if path in entries:
                fail("Cannot use an external project as an entry: " + path)
            if path in external and product.runtime.implementation != external[path].runtime.implementation:
                fail("Multiple producers for external project: " + path)
            external[path] = product
            if product.key in graph.projects:
                used = True
        if not used:
            fail("External graph has no owned project reachable from this selection")

    if ctx.attr.partition_contracts:
        batch = ctx.attr.partition_contracts[PartitionContractsInfo]
        target = ctx.attr.restore_partition or ctx.label.name
        contract = batch.files[target]
        bindings = batch.bindings[target]
    else:
        contract = ctx.actions.declare_file(ctx.label.name + ".contract.json")
        selection = _selection(ctx, entries, reachable, external)
        bindings = selection["ExternalProjects"]
        _write_contracts(ctx, runner, tc, {contract: selection})

    # In a single-consumer graph, the SDK still reads indirect DLLs for runtime
    # versions and copy-local. Producer manifests key those observations.
    prune = any([b["ReferenceOnly"] for b in bindings.values()])
    direct = reachable[entries[0]] if prune else []
    runtime_inputs = {}
    outputs = {}
    compiler_inputs = {}
    runtime_files = {}
    directories = {}
    for key, value in ctx.attr.project_outputs.items():
        project, _framework = key.split("|")
        if project not in reachable:
            continue
        directory, assembly, kind = value
        if project not in external:
            outputs[key] = value
            directories[directory] = True
            continue
        product = external[project]
        if product.key != key or kind != "Library":
            fail("Expected a matching external library configuration: " + key)
        implementation = directory + "/" + assembly
        reference, symbols = ctx.attr.project_artifacts[key]
        binding = bindings[project]
        staged = ".graph-refs/" + implementation
        if binding["ReferenceOnly"]:
            if not product.compile.reference or not product.compile.dependencies:
                fail("Missing partition reference products: " + key)
            compiler_inputs[staged] = product.compile.reference
            compiler_inputs[staged + ".references.json"] = product.compile.dependencies
        elif binding["ResolveDependencies"]:
            if not product.runtime.index:
                fail("Missing copy index for external assembly resolution: " + key)
            compiler_inputs[staged] = product.runtime.implementation
            compiler_inputs[staged + ".copies.json"] = product.runtime.index
            if product.compile.reference:
                compiler_inputs[".graph-refs/" + reference] = product.compile.reference
        else:
            compiler_inputs[staged] = product.compile.reference or product.runtime.implementation
        if prune and project not in direct and product.compile.reference:
            runtime_inputs[project] = product.compile.reference.path
        runtime_files[implementation] = product.runtime.implementation
        if product.runtime.symbols:
            runtime_files[symbols] = product.runtime.symbols

    if len(outputs) + len(bindings) != len(reachable):
        fail("Expected a single synchronized configuration per selected project")
    definitions = {path: True for path in ctx.attr.project_definitions}
    excluded = {path: True for files in ctx.attr.project_inputs.values() for path in files}
    for project in reachable:
        for path in ctx.attr.project_inputs[project]:
            if project not in external or path in definitions:
                excluded.pop(path, None)

    return struct(
        contract = contract,
        excluded = excluded,
        references = reachable,
        outputs = outputs,
        external = external,
        compiler_inputs = compiler_inputs,
        runtime_inputs = runtime_inputs,
        runtime_files = runtime_files,
        copies = {directory: copies for directory, copies in ctx.attr.runtime_copies.items() if directory in directories},
    )

def project_boundary(ctx, selection, artifacts):
    """Return all accessible producers, including transitive project references.

    Args:
      ctx: Graph action context.
      selection: Result of select_projects.
      artifacts: Local split graph artifacts.

    Returns:
      A binding for downstream project selections, or None.
    """
    if not selection:
        return None
    products = dict(selection.external)
    for key, product in artifacts.projects.items():
        products[key.split("|")[0]] = struct(
            key = key,
            compile = struct(reference = product.reference, dependencies = product.dependencies),
            runtime = struct(
                implementation = product.implementation,
                symbols = product.symbols,
                index = artifacts.indexes.get(selection.outputs[key][0]),
            ),
        )
    return struct(contract = ctx.file.contract, products = products)
