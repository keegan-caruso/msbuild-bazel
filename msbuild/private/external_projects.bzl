"""Select a project's build closure and bind already-built project references."""

load("//msbuild:groups.bzl", "ProjectGroupContractInfo")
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

def _write_contracts(ctx, plans, grouped = False):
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
        mode = "managed" if grouped else "unified",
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

def _group_products(info, graphs):
    group = info.group
    expected = {label: True for label in group.groups[group.label].deps}
    producers = {}
    for graph in graphs:
        dependency = getattr(graph.boundary, "group", None)
        if not dependency or dependency.sync != info.sync or dependency.configuration != info.configuration or dependency.framework != info.framework:
            fail("External group builds must select contracts from the same Sync target")
        label = dependency.group.label
        if not expected.pop(label, False) or dependency.group.plan != group.scopes[label].plan:
            fail("Unexpected or duplicate direct external project group: " + label)

        # Compare producer identities, not their transitive product Files. A
        # diamond can share a producer, but cannot bind one group to two Builds.
        for owner, producer in graph.boundary.producers.items():
            if owner in producers and producers[owner] != producer:
                fail("Multiple producers for external project: " + sorted(group.groups[owner].projects)[0])
            producers[owner] = producer
    if expected:
        fail("Missing direct external project group builds: " + ", ".join(sorted(expected)))
    return struct(
        producers = producers,
        compiler_files = depset(transitive = [graph.boundary.compiler_files for graph in graphs]),
        compiler_staging = depset(transitive = [graph.boundary.compiler_staging for graph in graphs]),
        product_rows = depset(transitive = [graph.boundary.product_rows for graph in graphs]),
        runtime_files = depset(transitive = [graph.boundary.runtime_files for graph in graphs]),
        runtime_inputs_files = depset(transitive = [graph.boundary.runtime_inputs_files for graph in graphs]),
    )

def _select_group(ctx, info, graphs, tc):
    if not ctx.attr.split_outputs or ctx.attr.target != "Build" or ctx.attr.entry_projects or ctx.attr.project_roots or ctx.attr.partition_contracts or ctx.attr.retain_intermediates or ctx.attr.contract_json:
        fail("Split group contracts require an ordinary Build with group-derived project selection")
    if ctx.attr.input_paths or ctx.attr.source_root or ctx.attr.bindings or ctx.attr.packages:
        fail("Split group contracts require authored project sources and SDK reference boundaries")
    if info.dotnet != tc.dotnet or info.sdk_version != tc.sdk_version or info.sdk.to_list() != tc.sdk.to_list():
        fail("Group Build must use its Sync SDK")
    for graph in graphs:
        if graph.dotnet != tc.dotnet or graph.sdk.to_list() != tc.sdk.to_list():
            fail("External group Build must use the consumer SDK")

    group = info.group
    owned = {path: True for path in group.projects}
    external = _group_products(info, graphs)
    outputs = {}
    artifacts = {}
    bindings = {}
    references = {}
    names = {}
    locked = bool(getattr(info, "package_lock", None) or ctx.attr.package_lock)
    for path, label in sorted(group.owners.items()):
        metadata = group.groups[label].projects[path]
        framework = metadata.framework
        assembly = metadata.assembly
        key = path + "|" + framework
        folder = path.rpartition("/")[0]
        prefix = folder + "/" if folder else ""
        directory = prefix + "bin/" + info.configuration + "/" + framework
        implementation = directory + "/" + assembly
        reference = prefix + "obj/" + info.configuration + "/" + framework + "/ref/" + assembly
        symbols = implementation.removesuffix(".dll") + ".pdb"
        identity = assembly.lower()
        if identity in names:
            fail("Split group contracts require distinct assembly names: " + assembly)
        names[identity] = True
        artifacts[key] = [reference, symbols]
        if path in owned:
            references[path] = len(group.owners) > 1
            outputs[key] = [directory, assembly, metadata.kind]
            continue
        if label not in external.producers or metadata.kind != "Library":
            fail("Expected matching external library reference and symbols for " + key)
        reference_only = locked and len(group.scopes[label].owners) > 1
        bindings[path] = {
            "Framework": framework,
            "Implementation": implementation,
            "Reference": reference,
            "Symbols": symbols,
            "ResolveDependencies": reference_only,
            "ReferenceOnly": reference_only,
        }
    own_sources = {file.path: True for file in depset(transitive = [group.srcs, group.shared_srcs]).to_list()}
    excluded = {}
    staged_sources = []
    for file in group.closure_srcs.to_list():
        if file.extension == "cs" and file.path not in own_sources:
            excluded[file.path] = True
        else:
            staged_sources.append(file.path)

    contract = ctx.actions.declare_file(ctx.label.name + ".contract.json")
    _write_contracts(ctx, {contract: {
        "Entries": group.projects,
        "Projects": sorted(group.owners),
        "ExternalProjects": bindings,
        "Grouped": True,
        "StagedSources": sorted(staged_sources),
    }}, grouped = True)
    return struct(
        contract = contract,
        group = info,
        excluded = excluded,
        references = references,
        outputs = outputs,
        artifacts = artifacts,
        reference_inputs = True,
        external = bindings,
        producers = external.producers,
        product_rows = external.product_rows,
        compiler_inputs = {},
        compiler_files = external.compiler_files,
        compiler_staging = external.compiler_staging,
        runtime_inputs = {},
        runtime_files = external.runtime_files,
        runtime_inputs_files = external.runtime_inputs_files,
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
    if ProjectGroupContractInfo in ctx.attr.contract and (ctx.attr.split_outputs or graphs):
        return _select_group(ctx, ctx.attr.contract[ProjectGroupContractInfo], graphs, tc)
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
        rows = getattr(graph.boundary, "product_rows", None)
        for path, product in (rows.to_list() if rows != None else graph.boundary.products.items()):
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
                if getattr(product.runtime, "layout_omitted", False):
                    fail("Output layout omitted for " + project + "; include " + project + " in output_layouts on its producer for external assembly resolution")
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
    grouped = getattr(selection, "group", None)
    products = {} if grouped else dict(selection.external)
    compiler_files = []
    compiler_staging = []
    for key, product in artifacts.projects.items():
        products[key.split("|")[0]] = struct(
            key = key,
            compile = struct(reference = product.reference, dependencies = product.dependencies),
            runtime = struct(
                implementation = product.implementation,
                symbols = product.symbols,
                index = artifacts.indexes.get(selection.outputs[key][0]),
                layout_omitted = selection.outputs[key][0] in artifacts.omitted_directories,
            ),
        )
    if not grouped:
        return struct(contract = ctx.file.contract, products = products, group = None)
    for product in products.values():
        if not product.compile.reference or not product.runtime.symbols:
            fail("Expected matching external library reference and symbols for " + product.key)
        destination = ".graph-refs/" + selection.outputs[product.key][0] + "/" + product.runtime.implementation.basename
        if "\n" in destination or "\r" in destination:
            fail("Line break in graph staging path: " + repr(destination))
        compiler_files.append(product.compile.reference)
        compiler_staging.append((product.compile.reference, destination))
        if len(grouped.group.owners) > 1:
            if not product.compile.dependencies:
                # Executables cannot be selected as external libraries and do
                # not need a dependency metadata product of their own.
                if selection.outputs[product.key][2] == "Library":
                    fail("Missing external group reference metadata: " + product.key)
            else:
                compiler_files.append(product.compile.dependencies)
                compiler_staging.append((product.compile.dependencies, destination + ".references.json"))
    return struct(
        contract = ctx.file.contract,
        products = products,
        group = grouped,
        producers = selection.producers | {grouped.group.label: products[grouped.group.projects[0]].runtime.implementation},
        product_rows = depset(products.items(), transitive = [selection.product_rows]),
        compiler_files = depset(compiler_files, transitive = [selection.compiler_files]),
        compiler_staging = depset(compiler_staging, transitive = [selection.compiler_staging]),
        runtime_files = artifacts.runtime_files,
        runtime_inputs_files = artifacts.runtime_inputs_files,
    )
