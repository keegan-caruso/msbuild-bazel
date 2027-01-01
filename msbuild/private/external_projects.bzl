"""Select a project's build closure and bind already-built project references."""

load("//msbuild/private:native_tools.bzl", "ARTIFACT_TOOLCHAINS", "artifact_action")
load("//msbuild/private:sdk_identity.bzl", "same_sdk")
load(":closure.bzl", "closure_node", "visit_closure")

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

    # Paths can contain label syntax or cross a Bazel package boundary.
    labels = {path: ":" + name + "__projects/" + str(i) for i, path in enumerate(sorted(references))}
    for project, children in references.items():
        for child in children:
            if child not in labels:
                fail("Unknown synchronized project: " + child)
        _project_references(
            name = labels[project][1:],
            project = project,
            deps = [labels[child] for child in children],
            tags = ["manual"],
            visibility = ["//visibility:private"],
        )
    return labels

def _output_projects(outputs):
    projects = {}
    for key, values in outputs.items():
        project, framework = key.split("|")
        projects.setdefault(project, []).append((key, framework, values))
    return projects

def _reference_edges(roots):
    # Join shared reference closures once at the action or partition batch.
    rows = depset(transitive = [root[ProjectReferencesInfo].edges for root in roots])
    edges = {}
    for project, children in rows.to_list():
        if project in edges and edges[project] != children:
            fail("Conflicting synchronized project references: " + project)
        edges[project] = children
    return edges

def _reachable(entries, edges):
    reachable = {}
    queued = {path: True for path in entries}
    stack = list(queued)

    # Queue each project once. The bound does not scan unvisited components.
    for _ in range(len(edges) + 1):
        if not stack:
            break
        project = stack.pop()
        if project not in edges:
            fail("Unknown synchronized project: " + project)
        children = edges[project]
        reachable[project] = children
        for child in children:
            if child not in queued:
                queued[child] = True
                stack.append(child)
    return reachable

def _selection(ctx, entries, reachable, external, outputs):
    # A single downstream consumer can reconstruct indirect runtime edges
    # from its producers' assembly reference tables when every producer with
    # children and every indirect dependency exposes a reference assembly.
    artifacts_by_project = {project: ctx.attr.project_artifacts[key][0] for project in external for key, _, _ in outputs.get(project, [])}
    indirect = ctx.attr.reference_inputs and len(reachable) == len(external) + 1 and all([
        bool(artifacts_by_project.get(path)) and bool(artifacts_by_project.get(child))
        for path in external
        for child in reachable[path]
    ])

    bindings = {}
    for project in sorted(external):
        for key, framework, value in outputs.get(project, []):
            directory, assembly, _kind = value
            reference, symbols = ctx.attr.project_artifacts[key]
            resolve = ctx.attr.resolve_external_dependencies and bool(reachable[project])
            bindings[project] = {"Framework": framework, "Implementation": directory + "/" + assembly, "Reference": reference, "Symbols": symbols, "ResolveDependencies": resolve, "ReferenceOnly": resolve and indirect}
            if getattr(ctx.attr, "packaging", False):
                bindings[project]["Packaging"] = True
    return {"Entries": entries, "Projects": sorted(reachable), "ExternalProjects": bindings}

def _external_inputs(binding):
    input_path = ".graph-refs/" + binding["Implementation"]
    inputs = [input_path]
    if binding.get("ReferenceOnly"):
        inputs.append(input_path + ".references.json")
    elif binding.get("ResolveDependencies") or binding.get("Packaging"):
        if binding.get("ResolveDependencies"):
            inputs.append(input_path + ".copies.json")
        if binding.get("Reference"):
            inputs.append(".graph-refs/" + binding["Reference"])
        if binding.get("Packaging") and binding.get("Symbols"):
            inputs.append(".graph-refs/" + binding["Symbols"])
    return inputs

def _select_contract(contract, selection, coordinated = False):
    if (contract.get("Restore") != None or contract.get("EntryProperties") or
        (contract.get("PackageDigests") and contract.get("PartitionReferences") == None and not coordinated) or
        contract.get("InputTrees") or contract.get("ToolProperties") or
        contract.get("ExternalProjects") != None):
        fail("Project selection requires a plain SDK graph with fresh Restore")
    definitions = contract.get("DefinitionDigests") or {}
    kept_inputs = {path: True for path in contract.get("SharedInputs") or []}
    external_map = selection["ExternalProjects"]
    projects = {}
    for path in selection["Projects"]:
        project = contract["Projects"].get(path)
        if not project or not path.lower().endswith(".csproj") or not project.get("Configurations") or path not in definitions:
            fail("Expected one synchronized C# configuration: " + path)
        if len(project["Configurations"]) != 1:
            if not coordinated or path in external_map:
                fail("Expected one synchronized C# configuration: " + path)
            projects[path] = project
            for p in project.get("Inputs") or []:
                kept_inputs[p] = True
            for config in project["Configurations"]:
                if config.get("ImplementationDependencies") or config.get("OutputFiles") or (config.get("OutputDirectories") and not config.get("ReferenceBoundary")):
                    fail("Project requires a standard reference boundary: " + path)
                for p in config.get("Inputs") or []:
                    kept_inputs[p] = True
            continue
        config = project["Configurations"][0]
        if not config.get("ReferenceBoundary") or config.get("ImplementationDependencies") or config.get("OutputFiles"):
            fail("Project requires a standard reference boundary: " + path)
        if path in external_map:
            proj_inputs = [p for p in project.get("Inputs") or [] if p in definitions]
            cfg_inputs = [p for p in config.get("Inputs") or [] if p in definitions] + _external_inputs(external_map[path])
            new_config = dict(config, Inputs = cfg_inputs)
            new_config.pop("CompileGlobs", None)
            new_config.pop("PackOutputFiles", None)
            new_config.pop("PublishDirectory", None)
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
        DefinitionDigests = {k: definitions[k] for k in sorted(kept_inputs) if k in definitions},
        ExternalProjects = external_map,
    )
    if contract.get("PartitionReferences") != None:
        projected["PartitionReferences"] = {k: contract["PartitionReferences"][k] for k in projects if k in contract["PartitionReferences"]}
    return projected

def _source_json(file):
    return json.encode(file.short_path)

def _select_contract_action(ctx, contract_file, plan, outputs, grouped = False):
    artifact_action(
        ctx,
        arguments = ["select", contract_file.path, plan.path],
        inputs = [contract_file, plan],
        outputs = outputs,
        # Released native-v0.1.1 helpers predate contract selection.
        mode = "managed" if grouped else "unified",
        mnemonic = "MSBuildGraphContract",
    )

def _write_contracts(ctx, plans):
    if ctx.attr.contract_json:
        contract = json.decode(ctx.attr.contract_json)
        for file, selection in plans.items():
            ctx.actions.write(file, json.encode(_select_contract(contract, selection, getattr(ctx.attr, "coordinated", False))))
        return

    # The file-based selector only supports ordinary project selections.
    if getattr(ctx.attr, "coordinated", False) or getattr(ctx.attr, "packaging", False):
        fail("Coordinated and packaging partitions require contract_json. Rerun Sync to regenerate app_graph.")
    plan = ctx.actions.declare_file(ctx.label.name + ".selection.json")
    ctx.actions.write(plan, json.encode({file.path: selection for file, selection in plans.items()}))
    _select_contract_action(ctx, ctx.files.contract[0], plan, plans.keys())

PartitionContractsInfo = provider("Selected contracts and shared edge/output lookups.", fields = ["files", "bindings", "edges", "outputs", "coordinated"])

def _contracts(ctx):
    edges = _reference_edges(ctx.attr.project_roots)
    outputs = _output_projects(ctx.attr.project_outputs)
    plans = {}
    files = {}
    for name, entries in ctx.attr.entries.items():
        reachable = _reachable(entries, edges)
        owned = {path: True for path in ctx.attr.owners[name]}
        external = {path: True for path in reachable if path not in owned}
        file = ctx.actions.declare_file(name + ".contract.json")
        files[name] = file
        plans[file] = _selection(ctx, entries, reachable, external, outputs)
    _write_contracts(ctx, plans)
    return [PartitionContractsInfo(
        coordinated = ctx.attr.coordinated,
        files = files,
        bindings = {name: plans[file]["ExternalProjects"] for name, file in files.items()},
        edges = edges,
        outputs = outputs,
    )]

partition_contracts = rule(
    implementation = _contracts,
    attrs = {
        "contract": attr.label(allow_single_file = [".json"], mandatory = True),
        "contract_json": attr.string(),
        "entries": attr.string_list_dict(),
        "owners": attr.string_list_dict(),
        "coordinated": attr.bool(),
        "packaging": attr.bool(),
        "project_roots": attr.label_list(providers = [ProjectReferencesInfo]),
        "project_outputs": attr.string_list_dict(),
        "project_artifacts": attr.string_list_dict(),
        "reference_inputs": attr.bool(),
        "resolve_external_dependencies": attr.bool(),
    },
    toolchains = ARTIFACT_TOOLCHAINS,
)

def _group_products(info, graphs, whole):
    group = info.group
    expected = dict(group.direct_deps)
    for graph in graphs:
        dependency = getattr(graph.boundary, "group", None)
        if not dependency:
            fail("External group builds require grouped Sync contracts")
        label = dependency.group.label
        if expected.pop(label, None) != dependency.group.plan:
            fail("Unexpected or duplicate direct external project group: " + label)
        if dependency.sdk_version != info.sdk_version:
            fail("External group builds require matching SDK versions: " + label)
        if dependency.configuration != info.configuration:
            fail("External group builds require matching configuration: " + label)
        if dependency.framework != info.framework:
            fail("External group builds require matching framework overrides: " + label)
        if getattr(dependency.package_lock, "label", None) != getattr(info.package_lock, "label", None):
            fail("External group builds require matching package locks: " + label)
        if dependency.evaluation_inputs != info.evaluation_inputs:
            fail("External group builds require matching Sync evaluation inputs: " + label)

    if expected:
        fail("Missing direct external project group builds: " + ", ".join(sorted(expected)))
    if whole:
        # Validate the declarations but compile the whole closure together.
        graphs = []
    nodes = [graph.boundary.product_node for graph in graphs]
    if len(nodes) > 1:
        seen = {}

        def check_producer(node, products):
            project = products.keys()[0]
            if project in seen and seen[project] != node.key:
                fail("Multiple producers for external project: " + project)
            seen[project] = node.key

        visit_closure(nodes, check_producer, joins_only = True)
    return struct(
        product_nodes = nodes,
        producers = depset(transitive = [graph.boundary.producers for graph in graphs]),
        compiler_files = depset(transitive = [graph.boundary.compiler_files for graph in graphs]),
        compiler_staging = depset(transitive = [graph.boundary.compiler_staging for graph in graphs]),
        product_rows = depset(transitive = [graph.boundary.product_rows for graph in graphs]),
        runtime_files = depset(transitive = [graph.boundary.runtime_files for graph in graphs]),
        runtime_inputs_files = depset(transitive = [graph.boundary.runtime_inputs_files for graph in graphs]),
    )

def _group_paths(path, metadata, configuration, framework):
    folder = path.rpartition("/")[0]
    prefix = folder + "/" if folder else ""
    directory = getattr(metadata, "output", None) or prefix + "bin/" + configuration + "/" + framework
    implementation = directory + "/" + metadata.assembly
    reference = prefix + "obj/" + configuration + "/" + framework + "/ref/" + metadata.assembly
    return directory, implementation, reference, implementation.removesuffix(".dll") + ".pdb"

def _group_project_json(record):
    return [json.encode(path) for path in record.projects]

def _select_group(ctx, info, graphs, tc):
    if ctx.attr.target != "Build" or ctx.attr.entry_projects or ctx.attr.project_roots or ctx.attr.partition_contracts or ctx.attr.retain_intermediates or ctx.attr.contract_json:
        fail("Split group contracts require an ordinary Build with group-derived project selection")
    if ctx.attr.input_paths or ctx.attr.source_root or ctx.attr.bindings or ctx.attr.packages:
        fail("Split group contracts require authored project sources and SDK reference boundaries")
    if info.dotnet != tc.dotnet or info.sdk_version != tc.sdk_version or not same_sdk(info, tc):
        fail("Group Build must use its Sync SDK")
    for graph in graphs:
        if graph.dotnet != tc.dotnet or not same_sdk(graph, tc):
            fail("External group Build must use the consumer SDK")

    group = info.group

    # F# inlining requires implementations, and locked reference inference
    # only qualifies single-framework C# graphs. Keep split publication.
    locked = bool(info.package_lock or ctx.attr.package_lock)
    whole = "fsproj" in group.extensions or (locked and ("vbproj" in group.extensions or group.multiple_frameworks))
    external = _group_products(info, graphs, whole)
    outputs = {}
    artifacts = {}
    references = {}
    if info.selection_error:
        fail(info.selection_error)
    for path, metadata in group.products:
        references[path] = group.multiple_projects
        for framework in metadata.frameworks:
            key = path + "|" + framework
            directory, _implementation, reference, symbols = _group_paths(path, metadata, info.configuration, framework)
            artifacts[key] = [reference, symbols]
            outputs[key] = [directory, metadata.assembly, metadata.kind]
    return struct(
        contract = info.contract_file if whole else _group_selection_contract(ctx, info),
        group = info,
        excluded = {},
        references = references,
        outputs = outputs,
        artifacts = artifacts,
        reference_inputs = not whole,
        external = {},
        has_external = bool(graphs) and not whole,
        producers = external.producers,
        product_nodes = external.product_nodes,
        product_rows = external.product_rows,
        compiler_inputs = {},
        compiler_files = external.compiler_files,
        compiler_staging = external.compiler_staging,
        runtime_inputs = {},
        runtime_files = external.runtime_files,
        runtime_inputs_files = external.runtime_inputs_files,
    )

def _group_selection_contract(ctx, info):
    group = info.group
    contract = ctx.actions.declare_file(ctx.label.name + ".contract.json")
    plan = ctx.actions.declare_file(ctx.label.name + ".selection.json")
    locked = bool(getattr(info, "package_lock", None) or ctx.attr.package_lock)
    group_label = group.label
    configuration = info.configuration

    def external_json(record):
        if record.label == group_label:
            return []
        rows = []
        for path, metadata in record.products:
            reference_only = locked and record.multiple_projects
            bindings = []
            for framework in metadata.frameworks:
                _directory, implementation, reference, symbols = _group_paths(path, metadata, configuration, framework)
                bindings.append({
                    "Framework": framework,
                    "Implementation": implementation,
                    "Reference": reference,
                    "Symbols": symbols,
                    "ResolveDependencies": reference_only,
                    "ReferenceOnly": reference_only,
                })
            if len(bindings) > 1:
                bindings[0]["AdditionalFrameworks"] = bindings[1:]
            rows.append(json.encode(path) + ":" + json.encode(bindings[0]))
        return rows

    content = ctx.actions.args()
    content.set_param_file_format("multiline")
    content.add("{" + json.encode(contract.path) + ':{"Entries":' + json.encode(group.projects) + ',"Grouped":true,"Projects":[')
    content.add_joined(group.records, map_each = _group_project_json, join_with = ",", expand_directories = False, omit_if_empty = False)
    content.add('],"ExternalProjects":{')
    content.add_joined(group.records, map_each = external_json, join_with = ",", expand_directories = False, allow_closure = True, omit_if_empty = False)
    content.add('},"StagedSources":[')
    content.add_joined(group.source_set.build_files, map_each = _source_json, join_with = ",", expand_directories = False, omit_if_empty = False)
    content.add("]}}")
    ctx.actions.write(plan, content)
    _select_contract_action(ctx, info.contract_file, plan, [contract], grouped = True)
    return contract

def select_projects(ctx, graphs, tc, group = None):
    """Bind reachable producer products and project the synchronized contract.

    Args:
      ctx: Graph action context.
      graphs: External MSBuildGraphInfo providers.
      tc: Execution toolchain.
      group: Optional resolved group contract metadata.

    Returns:
      The selected Build inputs, outputs and external product bindings.
    """
    if group:
        return _select_group(ctx, group, graphs, tc)
    entries = ctx.attr.entry_projects
    if not entries:
        if graphs:
            fail("External projects require entry_projects")
        return None
    batch = ctx.attr.partition_contracts[PartitionContractsInfo] if ctx.attr.partition_contracts else None
    coordinated = batch and batch.coordinated
    if not ctx.attr.split_outputs or (ctx.attr.target != "Build" and not coordinated) or ctx.attr.restore or ctx.attr.retain_intermediates:
        fail("Project selection requires split_outputs on Build with fresh Restore and no intermediate export")
    mapped_sources = ctx.attr.cache_restore and not ctx.attr.package_lock and not tc.is_windows
    if ctx.attr.bindings or (ctx.attr.input_paths and not mapped_sources) or ctx.attr.packages or (ctx.attr.package_lock and not ctx.attr.cache_restore and not coordinated):
        fail("Project selection requires plain synchronized SDK projects")

    target = (getattr(ctx.attr, "restore_partition", None) or ctx.label.name) if batch else None
    edges = batch.edges if batch else _reference_edges(ctx.attr.project_roots)
    configured = batch.outputs if batch else _output_projects(ctx.attr.project_outputs)
    reachable = _reachable(entries, edges)
    nodes = []
    for graph in graphs:
        if not graph.boundary or graph.boundary.contract != ctx.files.contract[0] or graph.dotnet != tc.dotnet or not same_sdk(graph, tc):
            fail("External projects must use the same synchronized contract and SDK")
        used = any([path in reachable and product.key in graph.projects for path, product in graph.boundary.products.items()])
        if not used:
            fail("External graph has no owned project reachable from this selection")
        nodes.append(graph.boundary.product_node)
    external = {}
    omitted = [False]

    def bind(_node, products):
        for path, product in products.items():
            if path not in reachable:
                omitted[0] = True
                continue
            if path in entries:
                fail("Cannot use an external project as an entry: " + path)
            if path in external and product.runtime.implementation != external[path].runtime.implementation:
                fail("Multiple producers for external project: " + path)
            external[path] = product

    visit_closure(nodes, bind)

    # Only a narrowed boundary needs new rows. Cut its incoming edges so
    # unrelated ancestor products cannot leak to downstream consumers.
    products = depset(external.items()) if omitted[0] else depset(transitive = [graph.boundary.product_rows for graph in graphs])

    if batch:
        contract = batch.files[target]
        bindings = batch.bindings[target]
    else:
        contract = ctx.actions.declare_file(ctx.label.name + ".contract.json")
        selection = _selection(ctx, entries, reachable, external, configured)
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
    for project in reachable:
        for key, _framework, value in configured.get(project, []):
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
            if binding.get("Packaging"):
                compiler_inputs[staged] = product.runtime.implementation
                if product.compile.reference:
                    compiler_inputs[".graph-refs/" + reference] = product.compile.reference
                if product.runtime.symbols:
                    compiler_inputs[".graph-refs/" + symbols] = product.runtime.symbols
            if prune and project not in direct and product.compile.reference:
                runtime_inputs[project] = product.compile.reference.path
            runtime_files[implementation] = product.runtime.implementation
            if product.runtime.symbols:
                runtime_files[symbols] = product.runtime.symbols

    if len({key.split("|")[0]: True for key in outputs}) + len(bindings) != len(reachable):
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
        product_rows = products,
        product_nodes = [] if omitted[0] else nodes,
    )

def project_boundary(selection, artifacts, contract_file):
    """Return all accessible producers, including transitive project references.

    Args:
      selection: Result of select_projects.
      artifacts: Local split graph artifacts.
      contract_file: Authoritative contract file for this graph.

    Returns:
      A binding for downstream project selections, or None.
    """
    if not selection:
        return None
    grouped = getattr(selection, "group", None)
    products = {}
    compiler_files = []
    compiler_staging = []
    multi = {path: True for path, metadata in grouped.group.products if len(metadata.frameworks) > 1} if grouped else {}
    for key, product in artifacts.projects.items():
        path = key.split("|")[0]
        products[key if path in multi else path] = struct(
            key = key,
            compile = struct(reference = product.reference, dependencies = product.dependencies),
            runtime = struct(
                implementation = product.implementation,
                symbols = product.symbols,
                index = artifacts.indexes.get(selection.outputs[key][0]),
                layout_omitted = selection.outputs[key][0] in artifacts.omitted_directories,
            ),
        )
    rows = depset(products.items(), transitive = [selection.product_rows])
    local = products | selection.external if selection.external and not selection.product_nodes else products
    node = closure_node(products.values()[0].runtime.implementation if products else selection.contract, local, selection.product_nodes)
    if not grouped:
        return struct(contract = contract_file, products = products, product_rows = rows, product_node = node, group = None)
    for product in products.values():
        if not selection.reference_inputs:
            continue
        if not product.compile.reference or not product.runtime.symbols:
            fail("Expected matching external project reference and symbols for " + product.key)
        destination = ".graph-refs/" + selection.outputs[product.key][0] + "/" + product.runtime.implementation.basename
        if "\n" in destination or "\r" in destination:
            fail("Line break in graph staging path: " + repr(destination))
        compiler_files.append(product.compile.reference)
        compiler_staging.append((product.compile.reference, destination))
        if grouped.group.multiple_projects:
            if not product.compile.dependencies:
                fail("Missing external group reference metadata: " + product.key)
            compiler_files.append(product.compile.dependencies)
            compiler_staging.append((product.compile.dependencies, destination + ".references.json"))
    return struct(
        contract = contract_file,
        products = products,
        group = grouped,
        producers = depset(
            [(grouped.group.label, products.values()[0].runtime.implementation, grouped.group.projects[0])],
            transitive = [selection.producers],
        ),
        product_rows = rows,
        product_node = node,
        compiler_files = depset(compiler_files, transitive = [selection.compiler_files]),
        compiler_staging = depset(compiler_staging, transitive = [selection.compiler_staging]),
        runtime_files = artifacts.runtime_files,
        runtime_inputs_files = artifacts.runtime_inputs_files,
    )
