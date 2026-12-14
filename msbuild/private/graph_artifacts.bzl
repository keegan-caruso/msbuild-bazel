"""Declare configured Build products and compose selected layouts on demand."""

load(":paths.bzl", _TOOLCHAIN = "TOOLCHAIN")

def _safe(path):
    if not path or "\\" in path or any([part in ["", ".", ".."] for part in path.split("/")]):
        fail("Expected a workspace-relative graph product: " + path)
    return path

def declare_artifacts(ctx, prefix):
    """Declare Build outputs for a single graph action.

    Args:
      ctx: Graph rule context.
      prefix: Output root including the trailing slash.

    Returns:
      Publication plan and configured products indexed by key and logical path.
    """
    if ctx.attr.target != "Build" or not ctx.attr.project_outputs:
        fail("split_outputs requires Build with configured project_outputs")
    files = {}
    trees = {}
    projects = {}
    for key, values in sorted(ctx.attr.project_outputs.items()):
        directory, assembly, _kind = values
        directory = _safe(directory)
        if directory in trees or "/" in assembly:
            fail("Expected a unique project directory and an assembly name: " + key)
        implementation = directory + "/" + _safe(assembly)
        reference, symbols = ctx.attr.project_artifacts.get(key, ["", ""])
        for path in [implementation, reference, symbols]:
            if not path:
                continue
            if path in files:
                fail("Duplicate configured product: " + path)
            files[path] = ctx.actions.declare_file(prefix + "files/" + _safe(path))
        trees[directory] = ctx.actions.declare_directory(prefix + "extras/" + directory)
        projects[key] = struct(
            implementation = files[implementation],
            reference = files.get(reference),
            symbols = files.get(symbols),
            extras = trees[directory],
        )
    for directory in trees:
        parts = directory.split("/")
        if any(["/".join(parts[:i]) in trees for i in range(1, len(parts))]):
            fail("Nested project output directories require unsplit publication: " + directory)

    # Index by logical path so even an SDK reference placed under bin/ref
    # survives a request for the complete runtime directory.
    runtime = {directory: [(tree, "")] for directory, tree in trees.items()}
    for path, file in files.items():
        components = path.split("/")
        for end in range(1, len(components)):
            directory = "/".join(components[:end])
            if directory in runtime:
                runtime[directory].append((file, "/".join(components[end:])))
                break
    plan = ctx.actions.declare_file(ctx.label.name + ".publication.json")
    ctx.actions.write(plan, json.encode({"Files": files.keys(), "Directories": trees.keys()}))
    trees[""] = ctx.actions.declare_directory(prefix + "other")
    return struct(plan = plan, runtime = runtime, projects = projects, files = files, trees = trees, outputs = files.values() + trees.values())

def runtime_inputs(artifacts, directory, destination):
    """Select only files that belong in this configured runtime directory.

    Args:
      artifacts: Split graph provider data.
      directory: Logical output directory.
      destination: Layout prefix, or "." for the root.

    Returns:
      Source and destination pairs.
    """
    prefix = "" if destination == "." else destination
    return [(file, prefix + "/" + path if prefix and path else prefix or path) for file, path in artifacts.runtime[directory]]

def layout_args(ctx, inputs):
    """Expand just the selected trees into the ArtifactTools manifest.

    Args:
      ctx: Consumer rule context.
      inputs: Pairs of artifact and destination.

    Returns:
      Arguments and the corresponding Bazel inputs.
    """
    destinations = {}
    for file, destination in inputs:
        destinations.setdefault(file, []).append(destination)

    def entries(file, expander):
        result = []
        for destination in destinations[file]:
            if file.is_directory:
                prefix = destination + "/" if destination else ""
                for child in expander.expand(file):
                    relative = child.path[len(file.path) + 1:]
                    result.append(json.encode({"source": child.path, "path": prefix + relative}))
            else:
                result.append(json.encode({"source": file.path, "path": destination}))
        return result

    args = ctx.actions.args()
    args.use_param_file("@%s", use_always = True)
    args.set_param_file_format("multiline")
    args.add_all(destinations.keys(), map_each = entries, expand_directories = False, allow_closure = True)
    return args, destinations.keys()

def compose_artifacts(ctx, output, inputs, mnemonic):
    """Materialize selected products in one action.

    Args:
      ctx: Consumer rule context.
      output: Declared layout tree.
      inputs: Pairs of source artifact and relative destination.
      mnemonic: Bazel action mnemonic.
    """
    request = ctx.actions.declare_file(ctx.label.name + ".composition.json")
    ctx.actions.write(request, json.encode({"output": output.path}))
    args, files = layout_args(ctx, inputs)
    tc = ctx.toolchains[_TOOLCHAIN]
    ctx.actions.run(
        executable = tc.dotnet,
        arguments = [tc.runner.path, "layout", request.path, args],
        inputs = depset(files + [request, tc.runner], transitive = [tc.runtime, tc.runner_support]),
        outputs = [output],
        mnemonic = mnemonic,
    )

def compose_workspace(ctx, output, artifacts):
    inputs = [(file, path) for path, file in artifacts.files.items()]
    inputs.extend([(tree, path) for path, tree in artifacts.trees.items()])
    compose_artifacts(ctx, output, inputs, "MSBuildGraphWorkspace")
