"""Select a project's build closure and bind already-built project references."""

def _closure(entries, edges):
    pending = entries
    seen = {}
    for _ in range(len(edges) + 1):
        if not pending:
            break
        children = []
        for project in pending:
            if project not in edges:
                fail("Unknown synchronized project: " + project)
            if project not in seen:
                seen[project] = True
                children.extend(edges[project])
        pending = children
    return seen

def select_projects(ctx, graphs, runner, tc):
    """Bind reachable producer products and project the synchronized contract.

    Args:
      ctx: Graph action context.
      graphs: External MSBuildGraphInfo providers.
      runner: GraphBuild tool directory.
      tc: Execution toolchain.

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
    if ctx.attr.bindings or ctx.attr.input_paths or ctx.attr.packages or ctx.attr.package_lock:
        fail("Project selection requires plain synchronized SDK projects")

    reachable = _closure(entries, ctx.attr.project_references)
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

    # A single downstream consumer can reconstruct indirect runtime edges
    # for a two-level fan-out from its producers' assembly reference tables.
    # Keep SDK probing for mixed ownership or deeper closures.
    indirect = ctx.attr.reference_inputs and len(reachable) == len(external) + 1 and all([
        not ctx.attr.project_references[child]
        for path in external
        for child in ctx.attr.project_references[path]
    ])
    outputs = {}
    bindings = {}
    compiler_inputs = {}
    runtime_files = {}
    directories = {}
    for key, value in ctx.attr.project_outputs.items():
        project, framework = key.split("|")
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
        resolve = ctx.attr.resolve_external_dependencies and bool(ctx.attr.project_references[project])
        bindings[project] = {"Framework": framework, "Implementation": implementation, "Reference": reference, "Symbols": symbols, "ResolveDependencies": resolve}
        staged = ".graph-refs/" + implementation
        if resolve and indirect:
            if not product.compile.reference or not product.compile.dependencies:
                fail("Missing partition reference products: " + key)
            bindings[project]["ReferenceOnly"] = True
            compiler_inputs[staged] = product.compile.reference
            compiler_inputs[staged + ".references.json"] = product.compile.dependencies
        elif resolve:
            if not product.runtime.index:
                fail("Missing copy index for external assembly resolution: " + key)
            compiler_inputs[staged] = product.runtime.implementation
            compiler_inputs[staged + ".copies.json"] = product.runtime.index
            if product.compile.reference:
                compiler_inputs[".graph-refs/" + reference] = product.compile.reference
        else:
            compiler_inputs[staged] = product.compile.reference or product.runtime.implementation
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

    plan = ctx.actions.declare_file(ctx.label.name + ".selection.json")
    ctx.actions.write(plan, json.encode({"Entries": entries, "Projects": sorted(reachable), "ExternalProjects": bindings}))
    contract = ctx.actions.declare_file(ctx.label.name + ".contract.json")

    # Direct partitions consume the selection alongside their other Bazel
    # inputs. Staged builds and workers still need a standalone contract.
    if not ctx.attr.sandbox_inputs:
        ctx.actions.run(
            executable = tc.dotnet,
            arguments = ["exec", runner.path + "/GraphBuild.dll", "select", ctx.file.contract.path, plan.path, contract.path],
            inputs = depset([runner, ctx.file.contract, plan], transitive = [tc.runtime]),
            outputs = [contract],
            mnemonic = "MSBuildGraphContract",
        )
    return struct(
        contract = contract,
        plan = plan,
        excluded = excluded,
        outputs = outputs,
        external = external,
        compiler_inputs = compiler_inputs,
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
