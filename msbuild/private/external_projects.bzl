"""Select a project's build closure and bind already-built project references."""

load("//msbuild/private:native_tools.bzl", "ARTIFACT_TOOLCHAINS", "artifact_action")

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

def _external_inputs(binding):
    input_path = ".graph-refs/" + binding["Implementation"]
    inputs = [input_path]
    if binding.get("ReferenceOnly"):
        inputs.append(input_path + ".references.json")
    elif binding.get("ResolveDependencies"):
        inputs.append(input_path + ".copies.json")
        if binding.get("Reference"):
            inputs.append(".graph-refs/" + binding["Reference"])
    return inputs

def _select_contract(contract, selection):
    if (contract.get("Restore") != None or contract.get("EntryProperties") or
        (contract.get("PackageDigests") and contract.get("PartitionReferences") == None) or
        contract.get("InputTrees") or contract.get("ToolProperties") or
        contract.get("ExternalProjects") != None):
        fail("Project selection requires a plain SDK graph with fresh Restore")
    definitions = contract.get("DefinitionDigests") or {}
    kept_inputs = {path: True for path in contract.get("SharedInputs") or []}
    external_map = selection["ExternalProjects"]
    projects = {}
    for path in selection["Projects"]:
        project = contract["Projects"].get(path)
        if not project or not path.lower().endswith(".csproj") or len(project.get("Configurations") or []) != 1 or path not in definitions:
            fail("Expected one synchronized C# configuration: " + path)
        config = project["Configurations"][0]
        if not config.get("ReferenceBoundary") or config.get("ImplementationDependencies") or config.get("OutputFiles"):
            fail("Project requires a standard reference boundary: " + path)
        if path in external_map:
            proj_inputs = [p for p in project.get("Inputs") or [] if p in definitions]
            cfg_inputs = [p for p in config.get("Inputs") or [] if p in definitions] + _external_inputs(external_map[path])
            new_config = dict(config, Inputs = cfg_inputs)
            new_config.pop("CompileGlobs", None)
            new_project = dict(project, Inputs = proj_inputs, Configurations = [new_config])
            new_project.pop("CompileGlobs", None)
        else:
            proj_inputs = project.get("Inputs") or []
            cfg_inputs = config.get("Inputs") or []
            new_project = dict(project, Configurations = [config])
        for p in proj_inputs:
            kept_inputs[p] = True
        for p in cfg_inputs:
            kept_inputs[p] = True
        projects[path] = new_project
    entries = selection["Entries"]
    if not entries or any([p not in projects or p in external_map for p in entries]) or any([p not in projects for p in external_map]):
        fail("Project selection requires owned entries and reachable external projects")
    projected = dict(
        contract,
        Entry = entries[0],
        Entries = entries,
        Projects = projects,
        DefinitionDigests = {k: v for k, v in definitions.items() if k in kept_inputs},
        ExternalProjects = external_map,
    )
    if contract.get("PartitionReferences") != None:
        projected["PartitionReferences"] = {k: v for k, v in contract["PartitionReferences"].items() if k in projects}
    return projected

def _write_contracts(ctx, plans):
    if ctx.attr.contract_json:
        contract = json.decode(ctx.attr.contract_json)
        for file, selection in plans.items():
            ctx.actions.write(file, json.encode(_select_contract(contract, selection)))
        return
    plan = ctx.actions.declare_file(ctx.label.name + ".selection.json")
    ctx.actions.write(plan, json.encode({file.path: selection for file, selection in plans.items()}))
    artifact_action(
        ctx,
        arguments = ["select", ctx.file.contract.path, plan.path],
        inputs = [ctx.file.contract, plan],
        outputs = plans.keys(),
        # Released native-v0.1.1 helpers predate contract selection.
        mode = "unified",
        mnemonic = "MSBuildGraphContract",
    )

PartitionContractsInfo = provider("Selected contracts by partition target.", fields = ["files", "bindings", "reachable"])

def _contracts(ctx):
    roots = {root[ProjectReferencesInfo].project: root[ProjectReferencesInfo].edges for root in ctx.attr.project_roots}
    plans = {}
    files = {}
    reachable_by_partition = {}
    for name, entries in ctx.attr.entries.items():
        reachable = dict(depset(transitive = [roots[path] for path in entries]).to_list())
        reachable_by_partition[name] = reachable
        external = {path: True for path in reachable if path not in ctx.attr.owners[name]}
        file = ctx.actions.declare_file(name + ".contract.json")
        files[name] = file
        plans[file] = _selection(ctx, entries, reachable, external)
    _write_contracts(ctx, plans)
    return [PartitionContractsInfo(
        files = files,
        bindings = {name: plans[file]["ExternalProjects"] for name, file in files.items()},
        reachable = reachable_by_partition,
    )]

partition_contracts = rule(
    implementation = _contracts,
    attrs = {
        "contract": attr.label(allow_single_file = [".json"], mandatory = True),
        "contract_json": attr.string(),
        "entries": attr.string_list_dict(),
        "owners": attr.string_list_dict(),
        "project_roots": attr.label_list(providers = [ProjectReferencesInfo]),
        "project_outputs": attr.string_list_dict(),
        "project_artifacts": attr.string_list_dict(),
        "reference_inputs": attr.bool(),
        "resolve_external_dependencies": attr.bool(),
    },
    toolchains = ARTIFACT_TOOLCHAINS,
)

def select_projects(ctx, graphs, tc, linux_stable_paths = False):
    """Bind reachable producer products and project the synchronized contract.

    Args:
      ctx: Graph action context.
      graphs: External MSBuildGraphInfo providers.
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

    batch = ctx.attr.partition_contracts[PartitionContractsInfo] if ctx.attr.partition_contracts else None
    target = (getattr(ctx.attr, "restore_partition", None) or ctx.label.name) if batch else None
    if batch and target in batch.reachable:
        reachable = batch.reachable[target]
    else:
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

    if batch:
        contract = batch.files[target]
        bindings = batch.bindings[target]
    else:
        contract = ctx.actions.declare_file(ctx.label.name + ".contract.json")
        selection = _selection(ctx, entries, reachable, external)
        bindings = selection["ExternalProjects"]
        _write_contracts(ctx, {contract: selection})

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
    if ctx.attr.srcs_scoped:
        excluded = {}
    else:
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
