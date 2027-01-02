"""Downstream consumer rules for MSBuild graph outputs, layouts, binaries, and tests."""

load(":artifact_tools.bzl", "ARTIFACT_TOOLCHAINS", "LAUNCH_TOOLCHAINS", "artifact_action", "windows_target")
load(":graph_artifacts.bzl", "compose_artifacts", "compose_runtime", "require_output_layout", "runtime_inputs", "runtime_manifest_inputs", "runtime_path_inputs", "workspace_selection_args")
load(":paths.bzl", "safe_relative_path", _TOOLCHAIN = "TOOLCHAIN")
load(":project_launch.bzl", "project_layout", "supports_runfiles", _create_executable_launcher = "create_executable_launcher", _create_test_protocol_launcher = "create_test_protocol_launcher")
load(":providers.bzl", "DeferredProjectOutputsInfo", "MSBuildGraphInfo", "MSBuildGraphRestoreInfo", "MSBuildLayoutInfo", "MSBuildRuntimeInfo")
load(":shell_launcher.bzl", _shell_launcher_attrs = "shell_launcher_attrs")
load(":test_options.bzl", _TEST_OPTIONS_ATTRS = "TEST_OPTIONS_ATTRS", _validate_test = "validate_test")

visibility(["//msbuild"])

def _project_key(graph, project, framework):
    candidates = [key for key in graph.projects if key.split("|")[0] == project and (not framework or key.split("|")[1] == framework)]
    if len(candidates) != 1:
        fail("Select one generated project/framework with project and framework: " + project)
    return candidates[0]

def _project_output(graph, project, framework):
    return graph.projects[_project_key(graph, project, framework)]

def _workspace_layout(ctx, workspace, output, selections, mnemonic):
    if workspace == None:
        fail("This partition has no workspace. Select a declared product or consume the aggregate graph.")
    request = ctx.actions.declare_file(ctx.label.name + ".layout.json")
    ctx.actions.write(request, json.encode({"output": output.path}))
    args = workspace_selection_args(ctx, workspace, selections, include_directories = True)
    artifact_action(
        ctx,
        arguments = ["layout", request.path, args],
        inputs = [workspace, request],
        outputs = [output],
        mnemonic = mnemonic,
    )

def _copy_project_output(ctx, graph, directory, assembly, suffix, mnemonic):
    require_output_layout(graph.artifacts, directory, directory = True)
    output = ctx.actions.declare_directory(ctx.label.name + suffix)
    if graph.artifacts and directory in graph.artifacts.runtime and directory + "/" + assembly in graph.artifacts.files:
        compose_runtime(ctx, output, graph.artifacts, [(directory, ".")], mnemonic)
    else:
        _workspace_layout(ctx, graph.directory, output, [(directory + "/", assembly, ".")], mnemonic)
    return output

def _native_runtime(ctx, graph, directory, assembly, data):
    if ctx.target_platform_has_constraint(ctx.attr._launcher_windows_constraint[platform_common.ConstraintValueInfo]):
        fail("native_runfiles requires a POSIX target")
    if not assembly.endswith(".dll") or not graph.artifacts or directory not in graph.artifacts.runtime:
        fail("native_runfiles requires a split Build graph and a .dll entry assembly")
    files = {}
    copies = []
    tree = None
    index = None
    for file, path, selected in runtime_inputs(graph.artifacts, directory, "."):
        if not path:
            tree = file
            continue
        files[path] = file
        if selected:
            index = selected
            copies.append(path)
    if assembly not in files:
        fail("Entry assembly is not a declared split output: " + assembly)

    # Tree children have no individual File at analysis time. Only expose the
    # manifests and synchronized package files. Reject dynamic copy selection.
    stem = assembly.removesuffix(".dll")
    names = [stem + ".deps.json", stem + ".runtimeconfig.json"] + graph.artifacts.runfiles_extras.get(directory, [])
    occupied = {path.lower(): True for path in files}
    metadata = []
    for name in names:
        if not safe_relative_path(name) or "/" in name or name.lower() in occupied:
            fail("Invalid or duplicate runfile metadata: " + name)
        occupied[name.lower()] = True
        metadata.append(ctx.actions.declare_file(ctx.label.name + ".app/" + name))

    # dotnet canonicalizes the entry point before probing for its siblings.
    # Keep the entry and tree members physical. Bazel links declared products.
    entry = ctx.actions.declare_file(ctx.label.name + ".app/" + assembly)
    original = files.pop(assembly)
    artifact_action(
        ctx,
        arguments = ["metadata", tree.path, index.path if index else "", json.encode(sorted(copies)), original.path, entry.dirname] + [f.basename for f in metadata],
        inputs = [tree, original] + ([index] if index else []),
        outputs = metadata + [entry],
        mnemonic = "MSBuildRunfilesMetadata",
    )
    files[assembly] = entry
    for f in metadata:
        files[f.basename] = f
    for row in data:
        if not safe_relative_path(row.destination) or row.destination.lower() in occupied:
            fail("Unsafe or conflicting runfile: " + row.destination)
        occupied[row.destination.lower()] = True
        files[row.destination] = row.file
    for path in files:
        parts = path.split("/")
        for i in range(1, len(parts)):
            if "/".join(parts[:i]).lower() in occupied:
                fail("Conflicting runfile: " + path)
    links = {}
    for path, source in files.items():
        if source in metadata or source == entry:
            continue
        link = ctx.actions.declare_file(ctx.label.name + ".app/" + path)
        ctx.actions.symlink(output = link, target_file = source)
        links[path] = link
    return files | links

def _runtime(ctx, test = False):
    graph = ctx.attr.graph[MSBuildGraphInfo]
    assembly = ctx.attr.assembly
    data = []
    for target, path in ctx.attr.data_paths.items():
        files = target[DefaultInfo].files.to_list()
        if len(files) != 1 or files[0].is_directory:
            fail("data_paths requires one file per label")
        data.append(struct(file = files[0], destination = path))
    if ctx.attr.project:
        if assembly:
            fail("Use project or assembly, not both")
        if not graph.projects and DeferredProjectOutputsInfo in ctx.attr.graph:
            if ctx.attr.native_runfiles:
                fail("native_runfiles requires a split Build graph and a .dll entry assembly")
            output = ctx.actions.declare_directory(ctx.label.name + ".runtime")
            if not test or ctx.attr.test_protocol == "executable":
                return _create_executable_launcher(ctx, None, output, data, test)
            return _create_test_protocol_launcher(ctx, ctx.toolchains[_TOOLCHAIN], None, output, data, graph.coverage_sources)
        directory, assembly, kind = _project_output(graph, ctx.attr.project, ctx.attr.framework)
        if kind.lower() not in ["exe", "winexe"] and not (test and ctx.attr.test_protocol == "vstest"):
            fail("Run and executable tests require an executable project: " + ctx.attr.project)
    else:
        if not assembly or "/" not in assembly:
            fail("Specify a generated project or a workspace-relative assembly path")
        directory, assembly = assembly.rsplit("/", 1)
    for path in [directory, assembly]:
        if not safe_relative_path(path):
            fail("Runtime outputs must be safe workspace-relative paths")
    require_output_layout(graph.artifacts, directory, directory = True)
    automatic = (ctx.attr.infer_runfiles and graph.artifacts and directory in graph.artifacts.runfiles_extras and
                 assembly.endswith(".dll") and supports_runfiles(ctx, test))
    if ctx.attr.native_runfiles or automatic:
        if test and ctx.attr.test_protocol != "executable":
            fail("native_runfiles requires an executable test")
        files = _native_runtime(ctx, graph, directory, assembly, data)
        return _create_executable_launcher(ctx, assembly, None, data, test, app_files = files)
    can_split = bool(graph.artifacts and directory in graph.artifacts.runtime and directory + "/" + assembly in graph.artifacts.files)
    if test and ctx.attr.test_protocol in ["mtp", "vstest"] and can_split:
        return _create_test_protocol_launcher(
            ctx,
            ctx.toolchains[_TOOLCHAIN],
            assembly.removesuffix(".dll"),
            None,
            data,
            graph.coverage_sources,
            split_inputs = runtime_manifest_inputs(graph.artifacts, directory),
        )
    if (not test or ctx.attr.test_protocol == "executable") and can_split and windows_target(ctx):
        return _create_executable_launcher(
            ctx,
            assembly.removesuffix(".dll") + ".dll",
            None,
            data,
            test,
            split_inputs = runtime_manifest_inputs(graph.artifacts, directory),
        )
    output = _copy_project_output(ctx, graph, directory, assembly, ".runtime", "MSBuildGraphRuntime")
    if not test or ctx.attr.test_protocol == "executable":
        return _create_executable_launcher(ctx, assembly.removesuffix(".dll") + ".dll", output, data, test)
    return _create_test_protocol_launcher(ctx, ctx.toolchains[_TOOLCHAIN], assembly.removesuffix(".dll"), output, data, graph.coverage_sources)

def _test(ctx):
    _validate_test(ctx)
    if ctx.configuration.coverage_enabled and ctx.attr.test_protocol == "executable":
        fail("Instrumented coverage requires the mtp or vstest test protocol")
    return _runtime(ctx, test = True) + [coverage_common.instrumented_files_info(ctx, dependency_attributes = ["graph"])]

_RUNTIME_ATTRS = {
    "_project_launch_template": attr.label(default = Label("//msbuild/private:project_launch.sh.tpl"), allow_single_file = True),
    "infer_runfiles": attr.bool(),
    "native_runfiles": attr.bool(doc = "Use a read-only POSIX split runtime in Bazel runfiles."),
    "graph": attr.label(providers = [MSBuildGraphInfo], mandatory = True),
    "project": attr.string(),
    "framework": attr.string(),
    "assembly": attr.string(),
    "data_paths": attr.label_keyed_string_dict(allow_files = True),
} | _shell_launcher_attrs()

_CUSTOM_ATTRS = {
    "runtime_host": attr.label(providers = [MSBuildRuntimeInfo], mandatory = True),
    "pe_toolchain": attr.label(providers = [platform_common.ToolchainInfo]),
}

def _launcher_rule(*, test, custom_host, extra_attrs = {}, **options):
    attrs = _RUNTIME_ATTRS | extra_attrs
    if custom_host:
        attrs.update(_CUSTOM_ATTRS)
    if test:
        attrs.update(_TEST_OPTIONS_ATTRS)
    return rule(
        implementation = _test if test else _runtime,
        attrs = attrs,
        toolchains = ARTIFACT_TOOLCHAINS if custom_host else LAUNCH_TOOLCHAINS,
        executable = True,
        test = test,
        **options,
    )

def graph_test_rule(extra_attrs = {}, custom_host = False, **options):
    """Create the graph test rule, optionally with a producer transition.

    Args:
        extra_attrs: Additional configuration attributes.
        custom_host: Require an explicit runtime_host instead of a runtime toolchain.
        **options: Additional rule declaration parameters.

    Returns:
        A graph test rule.
    """
    return _launcher_rule(test = True, custom_host = custom_host, extra_attrs = extra_attrs, **options)

_toolchain_binary = _launcher_rule(test = False, custom_host = False)
_toolchain_test = graph_test_rule()
_host_binary = _launcher_rule(test = False, custom_host = True)
_host_test = graph_test_rule(custom_host = True)

def _launcher(name, test, native_runfiles, kwargs):
    if kwargs.get("runtime_host") == None:
        kwargs.pop("runtime_host", None)
        launcher = _toolchain_test if test else _toolchain_binary
    else:
        launcher = _host_test if test else _host_binary
        if kwargs.get("adapter_host") == None or type(kwargs.get("adapter_host")) == "select":
            kwargs["pe_toolchain"] = select({
                str(Label("@platforms//os:windows")): Label("//msbuild:pe_toolchain"),
                "//conditions:default": None,
            })
    launcher(name = name, infer_runfiles = native_runfiles == None, native_runfiles = native_runfiles, **kwargs)

def msbuild_graph_binary(name, native_runfiles = None, **kwargs):
    """Launch a graph application, automatically using qualified read-only runfiles."""
    _launcher(name, False, native_runfiles, kwargs)

def msbuild_graph_test(name, native_runfiles = None, **kwargs):
    """Run a graph test, automatically using qualified read-only runfiles."""
    _launcher(name, True, native_runfiles, kwargs)

def _layout(ctx):
    graph = ctx.attr.graph[MSBuildGraphInfo]
    if bool(ctx.attr.project) == bool(ctx.attr.projects):
        fail("Graph layout requires exactly one of project or projects")
    if ctx.attr.projects:
        if ctx.attr.framework:
            fail("framework cannot be combined with projects")
        selections = []
        for key, destination in sorted(ctx.attr.projects.items()):
            if key not in graph.projects:
                fail("Unknown configured graph layout project: " + key)
            directory, assembly, _kind = graph.projects[key]
            for path in [directory, assembly]:
                if not safe_relative_path(path):
                    fail("Graph layout requires safe workspace-relative outputs")
            if destination != "." and not safe_relative_path(destination):
                fail("Graph layout destination must be a safe relative path")
            selections.append((directory + "/", assembly, destination))
        output = ctx.actions.declare_directory(ctx.label.name + ".layout")
        if graph.artifacts:
            compose_runtime(ctx, output, graph.artifacts, [(prefix[:-1], destination) for prefix, _assembly, destination in selections], "MSBuildGraphLayout")
        else:
            _workspace_layout(ctx, graph.directory, output, selections, "MSBuildGraphLayout")
        return [DefaultInfo(files = depset([output])), MSBuildLayoutInfo(directory = output)]
    if not graph.projects and DeferredProjectOutputsInfo in ctx.attr.graph:
        output = ctx.actions.declare_directory(ctx.label.name + ".layout")
        project_layout(ctx, output)
        return [DefaultInfo(files = depset([output])), MSBuildLayoutInfo(directory = output)]
    directory, assembly, _kind = _project_output(graph, ctx.attr.project, ctx.attr.framework)
    for path in [directory, assembly]:
        if not safe_relative_path(path):
            fail("Graph layout requires safe workspace-relative outputs")
    output = _copy_project_output(ctx, graph, directory, assembly, ".layout", "MSBuildGraphLayout")
    return [DefaultInfo(files = depset([output])), MSBuildLayoutInfo(directory = output)]

msbuild_graph_layout = rule(
    implementation = _layout,
    toolchains = ARTIFACT_TOOLCHAINS,
    attrs = {
        "graph": attr.label(providers = [MSBuildGraphInfo], mandatory = True),
        "project": attr.string(),
        "framework": attr.string(),
        "projects": attr.string_dict(doc = "Configured project|framework keys mapped to layout directories; merge all selections in one action, rejecting conflicting file contents."),
    },
)

def _declare_output(ctx):
    path = ctx.attr.path
    if not safe_relative_path(path):
        fail("Graph output requires a safe workspace-relative path")
    name = ctx.label.name + "/" + path.rsplit("/", 1)[-1]
    return ctx.actions.declare_directory(name) if ctx.attr.directory else ctx.actions.declare_file(name)

def _workspace_output(ctx, output, contract, target, tree, workspace):
    request = ctx.actions.declare_file(ctx.label.name + ".output.json")
    ctx.actions.write(request, json.encode({
        "contract": contract.path,
        "workspace": workspace,
        "path": ctx.attr.path,
        "output": output.path,
        "directory": ctx.attr.directory,
        "bazelInputs": True,
        "restore": target == "Restore",
        "target": target,
    }))
    artifact_action(
        ctx,
        arguments = ["graph-output", request.path],
        inputs = [tree, contract, request],
        outputs = [output],
        mnemonic = "MSBuildGraphOutput",
    )
    return [DefaultInfo(files = depset([output]))]

def _restore_output(ctx):
    restore = ctx.attr.graph[MSBuildGraphRestoreInfo]
    if restore.directory == None:
        fail("This Restore target does not expose a single output tree")
    return _workspace_output(ctx, _declare_output(ctx), restore.contract, "Restore", restore.directory, restore.directory.path + "/prepared")

def _output(ctx):
    graph = ctx.attr.graph[MSBuildGraphInfo]
    if ctx.attr.project:
        if ctx.attr.path or ctx.attr.directory or ctx.attr.intermediate or not graph.artifacts:
            fail("Project artifact selection requires split_outputs and no path, directory or intermediate")
        key = _project_key(graph, ctx.attr.project, ctx.attr.framework)
        file = getattr(graph.artifacts.projects[key], ctx.attr.artifact or "implementation")
        if not file:
            fail("Missing " + ctx.attr.artifact + " for " + key)
        return [DefaultInfo(files = depset([file]))]
    if ctx.attr.artifact or ctx.attr.framework:
        fail("Specify project to select an assembly artifact")
    output = _declare_output(ctx)
    if ctx.attr.intermediate:
        if not graph.intermediates:
            fail("Intermediate exports require retain_intermediates = True on a Build, Pack or Publish graph")
        return _workspace_output(ctx, output, graph.contract, graph.target, graph.intermediates, graph.intermediates.path)
    return _published_output(ctx, graph, output)

def _published_output(ctx, graph, output):
    artifacts = graph.artifacts
    path = ctx.attr.path
    tree = graph.directory
    if artifacts and not ctx.attr.directory and path in artifacts.files:
        # Publication already validated ownership. Preserve the path export's
        # public name while depending only on the exact declared product.
        ctx.actions.symlink(output = output, target_file = artifacts.files[path])
        return [DefaultInfo(files = depset([output]))]
    require_output_layout(artifacts, path, directory = ctx.attr.directory)
    if artifacts and ctx.attr.directory and path in artifacts.runtime:
        compose_runtime(ctx, output, artifacts, [(path, ".")], "MSBuildGraphOutput")
        return [DefaultInfo(files = depset([output]))]
    workspace = None

    # A single publisher moves each retained project directory into its own
    # extras tree. Merged partitions still need workspace collision checks.
    if artifacts and (artifacts.omitted_directories or (tree and len(artifacts.other) == 1)):
        parts = path.split("/")
        for end in range(1, len(parts)):
            directory = "/".join(parts[:end])
            extras = artifacts.trees.get(directory)
            if not extras:
                continue
            selected = runtime_path_inputs(artifacts, directory, path, subtree = ctx.attr.directory)
            if not selected:
                # Extras retain their original logical suffix. Read metadata
                # and plain subtrees directly without duplicating the layout.
                tree = extras
                workspace = extras.path[:-len(directory) - 1]
            elif tree == None:
                # Only selected products and copy-local candidates need to be
                # merged with extras, retaining each conditional copy index.
                tree = ctx.actions.declare_directory(ctx.label.name + ".output-layout")
                compose_artifacts(ctx, tree, [(extras, directory, None)] + selected, "MSBuildGraphOutputLayout")
            break
    if tree == None:
        if artifacts and artifacts.omitted_directories:
            fail("No complete workspace output for " + path + "; select a declared product or a path inside a retained output layout, or enable all output layouts on its producer")
        fail("This partition has no workspace. Select a declared product or export the path from the aggregate graph.")
    return _workspace_output(ctx, output, graph.contract, graph.target, tree, workspace or tree.path)

_PATH_ATTRS = {
    "directory": attr.bool(default = False, doc = "Export a complete owned directory as a Bazel tree artifact."),
}

msbuild_restore_output = rule(
    implementation = _restore_output,
    attrs = _PATH_ATTRS | {
        "graph": attr.label(providers = [MSBuildGraphRestoreInfo], mandatory = True),
        "path": attr.string(mandatory = True, doc = "File or tree under the prepared Restore workspace."),
    },
    toolchains = ARTIFACT_TOOLCHAINS,
)

msbuild_graph_output = rule(
    implementation = _output,
    attrs = _PATH_ATTRS | {
        "graph": attr.label(providers = [MSBuildGraphInfo], mandatory = True),
        "path": attr.string(doc = "File or tree covered by contract-declared output ownership."),
        "project": attr.string(doc = "Select an individual configured Build product directly."),
        "framework": attr.string(),
        "artifact": attr.string(values = ["", "implementation", "reference", "symbols"]),
        "intermediate": attr.bool(default = False, doc = "Read SDK intermediate files instead of published products."),
    },
    toolchains = ARTIFACT_TOOLCHAINS,
)
