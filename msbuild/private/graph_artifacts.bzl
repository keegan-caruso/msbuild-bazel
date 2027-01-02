"""Declare configured Build products and compose selected layouts on demand."""

load("//msbuild/private:artifact_tools.bzl", "artifact_action")

visibility(["//msbuild", "//msbuild/testing"])

def _safe(path):
    if not path or "\\" in path or any([part in ["", ".", ".."] for part in path.split("/")]):
        fail("Expected a workspace-relative graph product: " + path)
    return path

def _check_directories(trees):
    for directory in trees:
        parts = directory.split("/")
        if any(["/".join(parts[:i]) in trees for i in range(1, len(parts))]):
            fail("Nested project output directories require unsplit publication: " + directory)

def declare_artifacts(ctx, prefix, selection):
    """Declare assembly outputs for a single graph action.

    Args:
      ctx: Graph rule context.
      prefix: Output root including the trailing slash.
      selection: Optional subset and external producer bindings.

    Returns:
      Publication plan and configured products indexed by key and logical path.
    """
    if ctx.attr.target not in ["Build", "Pack", "Publish"]:
        fail("split_outputs requires Build, Pack or Publish")
    if not (selection.outputs if selection else ctx.attr.project_outputs):
        fail("split_outputs requires %s with configured project_outputs" % ctx.attr.target)
    files = {}
    trees = {}
    directories = {}
    omitted_directories = {}
    selected = {project: True for project in ctx.attr.output_layouts} if getattr(ctx.attr, "select_output_layouts", False) else None
    grouped = getattr(selection, "group", None) != None
    grouped_copies = grouped and selection.group.group.multiple_projects
    producers = dict(selection.runtime_files) if selection and not grouped else {}
    copies = {} if grouped else (selection.copies if selection else ctx.attr.runtime_copies)
    outputs = selection.outputs if selection else ctx.attr.project_outputs
    project_artifacts = getattr(selection, "artifacts", ctx.attr.project_artifacts)
    reference_inputs = getattr(selection, "reference_inputs", ctx.attr.reference_inputs)
    projects = {}
    owned_runtime = []
    grouped_outputs = {}
    owners = {}
    multi = {path: True for path, product in selection.group.group.products if len(product.frameworks) > 1} if grouped else {}
    references = {}
    versions = {}
    for key, values in sorted(outputs.items()):
        directory, assembly, kind = values
        directory = _safe(directory)
        project = key.split("|")[0]
        if grouped and directory in directories:
            fail("Split group outputs require separate project directories: " + project)
        if directory in directories or "/" in assembly:
            fail("Expected a unique project directory and an assembly name: " + key)
        directories[directory] = project
        implementation = directory + "/" + _safe(assembly)
        reference, symbols = project_artifacts.get(key, ["", ""])
        for path in [implementation, reference, symbols]:
            if not path:
                continue
            if path in files:
                fail("Duplicate configured product: " + path)
            files[path] = ctx.actions.declare_file(prefix + "files/" + _safe(path))
        if grouped:
            framework = key.split("|")[1]
            owners[directory] = (project, framework)
            producer = (project, framework if project in multi else "")
            owned_runtime.append((producer, files[implementation], files.get(symbols)))
            grouped_outputs[directory] = [implementation, symbols]
        else:
            producers[implementation] = files[implementation]
            if symbols:
                producers[symbols] = files[symbols]
        if selected == None or project in selected:
            trees[directory] = ctx.actions.declare_directory(prefix + "extras/" + directory)
        else:
            omitted_directories[directory] = project
        if selection and reference_inputs and (grouped or kind == "Library") and selection.references[project]:
            references[implementation] = ctx.actions.declare_file(prefix + "references/" + implementation + ".json")
            if not grouped:
                project, framework = key.split("|")
                versions[implementation] = {
                    child: project_artifacts[child + "|" + framework][0]
                    for child in selection.references[project]
                    if project_artifacts.get(child + "|" + framework, ["", ""])[0]
                }
        projects[key] = struct(
            dependencies = references.get(implementation),
            implementation = files[implementation],
            reference = files.get(reference),
            symbols = files.get(symbols),
            extras = trees.get(directory),
        )
    _check_directories(directories)

    # Index by logical path so even an SDK reference placed under bin/ref
    # survives a request for the complete runtime directory.
    runtime = {directory: [(tree, "", None)] for directory, tree in trees.items()}
    for path, file in files.items():
        components = path.split("/")
        for end in range(1, len(components)):
            directory = "/".join(components[:end])
            if directory in runtime:
                runtime[directory].append((file, "/".join(components[end:]), None))
                break

    # The SDK may omit a copy or change its bytes. The small per-directory
    # index selects which declared inputs actually replace copy-local files.
    indexes = {}
    for directory, sources in copies.items():
        if directory not in directories or not sources:
            fail("Invalid runtime copy directory: " + directory)
        index = None
        if directory in runtime:
            index = ctx.actions.declare_file(prefix + "copies/" + directory + ".json")
            indexes[directory] = index
        seen = {}
        for source in sources:
            if source not in producers:
                fail("Expected a declared implementation or symbol file: " + source)
            file = producers[source]
            if file.basename in seen or directory + "/" + file.basename in files:
                fail("Conflicting runtime copy: " + directory + "/" + file.basename)
            seen[file.basename] = True
            if index:
                runtime[directory].append((file, file.basename, index))

    runtime_files = depset(owned_runtime, transitive = [selection.runtime_files]) if grouped else depset()
    runtime_inputs_files = depset(
        [file for _owner, implementation, symbols in owned_runtime for file in [implementation, symbols] if file],
        transitive = [selection.runtime_inputs_files],
    ) if grouped else depset()
    runtime_groups = {}
    if grouped:
        # The group owns direct products only. Candidate expansion belongs to
        # the consuming layout, not every upstream Build or output directory.
        if grouped_copies:
            for directory in trees:
                indexes[directory] = ctx.actions.declare_file(prefix + "copies/" + directory + ".json")
        group = struct(id = owned_runtime[0][1], owners = owners, files = runtime_files, inputs = runtime_inputs_files)
        runtime_groups = {directory: group for directory in trees}

    indirect = selection.runtime_inputs if selection else {}
    unused = ctx.actions.declare_file(prefix + "unused.txt") if indirect else None
    plan = ctx.actions.declare_file(ctx.label.name + ".publication.json")
    publication = {"Files": files.keys(), "Directories": trees.keys(), "References": references.keys(), "Versions": versions, "Indirect": indirect}
    if grouped:
        publication["Grouped"] = True
    if grouped_copies:
        publication["GroupedOutputs"] = grouped_outputs
        if selection.group.group.multiple_frameworks:
            publication["GroupedOwners"] = owners
    else:
        # A true singleton has no copy index. Preserve the legacy empty plan.
        publication["Copies"] = copies
    if omitted_directories:
        publication["OmittedDirectories"] = omitted_directories.keys()
    ctx.actions.write(plan, json.encode(publication))
    other = [ctx.actions.declare_directory(prefix + "other")]
    return struct(plan = plan, runtime_files = runtime_files, runtime_inputs_files = runtime_inputs_files, runtime_groups = runtime_groups, runfiles_extras = ctx.attr.runfiles_extras, unused = unused, indexes = indexes, runtime = runtime, projects = projects, files = files, trees = trees, omitted_directories = omitted_directories, other = other, outputs = files.values() + trees.values() + other + indexes.values() + references.values())

def merge_artifacts(parts):
    """Expose split products from all partitions without copying any files.

    Args:
      parts: Split artifact providers, one per partition.

    Returns:
      A combined view keyed by the original logical paths.
    """
    files = {}
    trees = {}
    projects = {}
    runtime = {}
    indexes = {}
    runtime_groups = {}
    for part in parts:
        require_output_layout(part, "", directory = True)
        for path, file in part.files.items():
            if path in files:
                fail("Duplicate configured product: " + path)
            files[path] = file
        for directory, tree in part.trees.items():
            if directory in trees:
                fail("Duplicate partition output directory: " + directory)
            trees[directory] = tree
        projects.update(part.projects)
        runtime.update(part.runtime)
        indexes.update(part.indexes)
        runtime_groups.update(getattr(part, "runtime_groups", {}))
    _check_directories(trees)
    return struct(runtime_groups = runtime_groups, runfiles_extras = parts[0].runfiles_extras, files = files, trees = trees, omitted_directories = {}, other = [tree for part in parts for tree in part.other], projects = projects, runtime = runtime, indexes = indexes)

def require_output_layout(artifacts, path, directory = False):
    """Reject exports that need an omitted project output layout.

    Args:
      artifacts: Optional split graph provider data.
      path: Requested logical path, or empty for the complete workspace.
      directory: Whether the request includes every descendant.
    """
    if not artifacts or path in artifacts.runtime:
        return
    for omitted, project in artifacts.omitted_directories.items():
        if path == omitted or path.startswith(omitted + "/") or (directory and (not path or omitted.startswith(path + "/"))):
            fail("Output layout omitted for " + project + " (" + omitted + "); include " + project + " in output_layouts on its producer")

def _runtime_selections(artifacts, selections):
    inputs = []
    for directory, destination in selections:
        require_output_layout(artifacts, directory, directory = True)
        prefix = "" if destination == "." else destination
        inputs.extend([(file, prefix + "/" + path if prefix and path else prefix or path, index) for file, path, index in artifacts.runtime[directory]])
    return inputs

def _runtime_copies(artifacts, selections):
    groups = {}
    by_directory = getattr(artifacts, "runtime_groups", {})
    for directory, destination in selections:
        group = by_directory.get(directory)
        if group and directory in artifacts.indexes:
            prefix = "" if destination == "." else destination + "/"
            groups.setdefault(group.id, (group, []))[1].append((group.owners[directory], prefix, artifacts.indexes[directory]))
    return groups.values()

def runtime_copy_candidate(producer, destination):
    """Match a different project, selecting the same TFM for multi-target producers."""
    return producer[0] != destination[0] and (not producer[1] or producer[1] == destination[1])

def runtime_inputs(artifacts, directory, destination):
    """Select runtime files for a terminal keyed export or runfiles consumer.

    Args:
      artifacts: Split graph provider data.
      directory: Logical output directory.
      destination: Layout prefix, or "." for the root.

    Returns:
      Source, destination and optional runtime copy index tuples.
    """
    selections = [(directory, destination)]
    inputs = _runtime_selections(artifacts, selections)
    seen = {path: True for _file, path, _index in inputs if path}

    # Keyed exports and runfiles need individual files at analysis time. Full
    # layouts instead use runtime_layout_args and keep these depsets deferred.
    for group, destinations in _runtime_copies(artifacts, selections):
        for owner, implementation, symbols in group.files.to_list():
            for own, prefix, index in destinations:
                if not runtime_copy_candidate(owner, own):
                    continue
                for file in [implementation, symbols]:
                    if not file:
                        continue
                    path = prefix + file.basename
                    if path in seen:
                        fail("Conflicting runtime copy: " + path)
                    seen[path] = True
                    inputs.append((file, path, index))
    return inputs

def runtime_path_inputs(artifacts, directory, path, subtree = False):
    """Select precise path inputs without scanning unrelated nested copies.

    Args:
      artifacts: Split graph provider data.
      directory: Logical output directory containing the path.
      path: Logical file or subtree requested below the directory.
      subtree: Include every descendant of the requested path.

    Returns:
      Only source/destination/index tuples matching the requested path.
    """

    # Grouped copy-local candidates are basenames at the runtime root. A
    # nested file or subtree can only intersect direct declared products.
    relative = path[len(directory) + 1:]
    inputs = _runtime_selections(artifacts, [(directory, directory)]) if "/" in relative else runtime_inputs(artifacts, directory, directory)
    return [entry for entry in inputs if entry[1] == path or (subtree and entry[1].startswith(path + "/"))]

def runtime_manifest_inputs(artifacts, directory, destination = "."):
    """Keep split launcher entries and their precise inputs deferred.

    Args:
      artifacts: Split graph provider data.
      directory: Logical output directory.
      destination: Layout prefix, or "." for the root.

    Returns:
      Direct entries, deferred copy groups and all referenced input Files.
    """
    selections = [(directory, destination)]
    entries = _runtime_selections(artifacts, selections)
    files = [file for file, _path, _index in entries]
    files.extend([index for _file, _path, index in entries if index])
    copies = []
    transitive = []
    for group, destinations in _runtime_copies(artifacts, selections):
        files.extend({index: True for _owner, _prefix, index in destinations}.keys())
        transitive.append(group.inputs)
        copies.append((group.files, destinations))
    return struct(entries = entries, copies = copies, files = depset(files, transitive = transitive))

def runtime_layout_args(ctx, artifacts, selections, inputs = []):
    """Create complete layouts without flattening grouped runtime depsets.

    Args:
      ctx: Consumer rule context.
      artifacts: Split graph provider data.
      selections: Logical directory and destination pairs.
      inputs: Additional source, destination and copy-index tuples.

    Returns:
      Manifest Args, direct inputs and transitive input depsets.
    """
    args, files = layout_args(ctx, inputs + _runtime_selections(artifacts, selections))
    transitive = []
    for group, destinations in _runtime_copies(artifacts, selections):
        files.extend({index: True for _owner, _prefix, index in destinations}.keys())
        transitive.append(group.inputs)
        _add_runtime_copy_args(args, group.files, destinations)
    return args, files, transitive

def _add_runtime_copy_args(args, rows, destinations):
    def entries(row):
        owner, implementation, symbols = row
        result = []
        for own, prefix, index in destinations:
            if runtime_copy_candidate(owner, own):
                result.extend([json.encode({"source": file.path, "path": prefix + file.basename, "copies": index.path}) for file in [implementation, symbols] if file])
        return result

    args.add_all(rows, map_each = entries, expand_directories = False, allow_closure = True)

def layout_param_args(ctx):
    """Create a multiline @param-file Args object for ArtifactTools manifests.

    Args:
      ctx: Calling rule context.

    Returns:
      Configured Args object using a multiline @param file.
    """
    args = ctx.actions.args()
    args.use_param_file("@%s", use_always = True)
    args.set_param_file_format("multiline")
    return args

def workspace_selection_args(ctx, workspace, selections, include_directories = False):
    """Expand an unsplit graph workspace tree once for selected project outputs.

    Args:
      ctx: Consumer rule context.
      workspace: Unsplit graph workspace tree artifact.
      selections: List of (prefix_with_slash, assembly, destination) tuples.
      include_directories: Emit empty-directory entries for each destination.

    Returns:
      Multiline @param-file Args object populated via map_each.
    """

    def entries(file, expander):
        by_prefix = {prefix: [] for prefix, _assembly, _destination in selections}
        for child in expander.expand(file):
            relative = child.path[len(file.path) + 1:]
            parts = relative.split("/")
            for end in range(1, len(parts)):
                prefix = "/".join(parts[:end]) + "/"
                if prefix in by_prefix:
                    by_prefix[prefix].append((relative, child))
        result = []
        for prefix, assembly, destination in selections:
            if include_directories:
                result.append(json.encode({"source": "", "path": destination, "directory": True}))
            target = "" if destination == "." else destination + "/"

            # Require the entry assembly at execution. aquery may expand args
            # before the producer tree's children are available.
            required = prefix + assembly
            result.append(json.encode({"source": file.path + "/" + required, "path": target + assembly}))
            for relative, child in by_prefix[prefix]:
                if relative != required:
                    result.append(json.encode({"source": child.path, "path": target + relative[len(prefix):]}))
        return result

    args = layout_param_args(ctx)
    args.add_all([workspace], map_each = entries, expand_directories = False, allow_closure = True)
    return args

def layout_args(ctx, inputs):
    """Expand just the selected trees into the ArtifactTools manifest.

    Args:
      ctx: Consumer rule context.
      inputs: Source, destination and optional runtime copy index tuples.

    Returns:
      Arguments and the corresponding Bazel inputs.
    """
    destinations = {}
    indexes = {}
    for file, destination, index in inputs:
        if index:
            indexes[index] = True
        destinations.setdefault(file, []).append((destination, index))

    def entries(file, expander):
        result = []
        for destination, index in destinations[file]:
            if file.is_directory:
                prefix = destination + "/" if destination else ""
                for child in expander.expand(file):
                    relative = child.path[len(file.path) + 1:]
                    result.append(json.encode({"source": child.path, "path": prefix + relative}))
            else:
                entry = {"source": file.path, "path": destination}
                if index:
                    entry["copies"] = index.path
                result.append(json.encode(entry))
        return result

    args = layout_param_args(ctx)
    args.add_all(destinations.keys(), map_each = entries, expand_directories = False, allow_closure = True)
    return args, destinations.keys() + indexes.keys()

def compose_artifacts(ctx, output, inputs, mnemonic):
    """Materialize selected products in one action.

    Args:
      ctx: Consumer rule context.
      output: Declared layout tree.
      inputs: Source, destination and optional runtime copy index tuples.
      mnemonic: Bazel action mnemonic.
    """
    args, files = layout_args(ctx, inputs)
    compose_layout(ctx, output, args, files, [], mnemonic)

def compose_layout(ctx, output, args, files, transitive, mnemonic):
    """Run a layout action with a preconfigured manifest.

    Args:
      ctx: Consumer rule context.
      output: Declared layout tree.
      args: Manifest arguments with deferred directory expansion.
      files: Direct input files.
      transitive: Transitive input depsets.
      mnemonic: Bazel action mnemonic.
    """
    request = ctx.actions.declare_file(ctx.label.name + ".composition.json")
    ctx.actions.write(request, json.encode({"output": output.path}))
    artifact_action(
        ctx,
        arguments = ["layout", request.path, args],
        inputs = files + [request],
        transitive = transitive,
        outputs = [output],
        mnemonic = mnemonic,
    )

def compose_workspace(ctx, output, artifacts):
    """Rebuild the logical product tree including verified copy-local files.

    Args:
      ctx: Graph rule context.
      output: Compatibility workspace tree.
      artifacts: Configured graph products.
    """
    require_output_layout(artifacts, "", directory = True)
    inputs = [(file, path, None) for path, file in artifacts.files.items()]
    inputs.extend([(tree, path, None) for path, tree in artifacts.trees.items()])
    inputs.extend([(tree, "", None) for tree in artifacts.other])

    # Direct products, extras and other trees are already included above.
    # Add only copy-local candidates, lazily, for each retained directory.
    for directory, entries in artifacts.runtime.items():
        inputs.extend([(file, directory + "/" + name, index) for file, name, index in entries if index])
    args, files = layout_args(ctx, inputs)
    transitive = []
    for group, destinations in _runtime_copies(artifacts, [(directory, directory) for directory in artifacts.runtime]):
        files.extend({index: True for _owner, _prefix, index in destinations}.keys())
        transitive.append(group.inputs)
        _add_runtime_copy_args(args, group.files, destinations)
    compose_layout(ctx, output, args, files, transitive, "MSBuildGraphWorkspace")

def compose_runtime(ctx, output, artifacts, selections, mnemonic):
    """Materialize complete runtime layouts with deferred candidate expansion.

    Args:
      ctx: Consumer rule context.
      output: Declared layout tree.
      artifacts: Split graph provider data.
      selections: Logical directory and destination pairs.
      mnemonic: Bazel action mnemonic.
    """
    args, files, transitive = runtime_layout_args(ctx, artifacts, selections)
    compose_layout(ctx, output, args, files, transitive, mnemonic)
