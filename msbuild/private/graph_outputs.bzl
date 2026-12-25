"""Downstream consumer rules for MSBuild graph outputs, layouts, binaries, and tests."""

load(":graph_artifacts.bzl", "compose_artifacts", "runtime_inputs")
load(":native_tools.bzl", "ARTIFACT_TOOLCHAINS", "NATIVE_TOOLS", "artifact_action", "build_launcher", "unified_native_tools", "windows_tools")
load(":paths.bzl", "safe_relative_path", _RUNTIME_TOOLCHAIN = "RUNTIME_TOOLCHAIN", _TOOLCHAIN = "TOOLCHAIN")
load(":project_launch.bzl", "supports_runfiles", _create_executable_launcher = "create_executable_launcher", _create_test_protocol_launcher = "create_test_protocol_launcher")
load(":providers.bzl", "MSBuildGraphInfo", "MSBuildGraphRestoreInfo", "MSBuildLayoutInfo", "MSBuildRuntimeInfo")
load(":shell_launcher.bzl", _SHELL_TOOLCHAIN = "SHELL_TOOLCHAIN", _shell_launcher_attrs = "shell_launcher_attrs")
load(":test_options.bzl", _TEST_OPTIONS_ATTRS = "TEST_OPTIONS_ATTRS", _validate_test = "validate_test")

def _project_key(graph, project, framework):
    candidates = [key for key in graph.projects if key.split("|")[0] == project and (not framework or key.split("|")[1] == framework)]
    if len(candidates) != 1:
        fail("Select one generated project/framework with project and framework: " + project)
    return candidates[0]

def _project_output(graph, project, framework):
    return graph.projects[_project_key(graph, project, framework)]

def _copy_project_output(ctx, graph, directory, assembly, suffix, mnemonic):
    output = ctx.actions.declare_directory(ctx.label.name + suffix)
    if graph.artifacts and directory in graph.artifacts.runtime and directory + "/" + assembly in graph.artifacts.files:
        compose_artifacts(ctx, output, runtime_inputs(graph.artifacts, directory, "."), mnemonic)
        return output
    action = dict(
        inputs = [graph.directory],
        outputs = [output],
        arguments = [graph.directory.path + "/" + directory, output.path, assembly],
        mnemonic = mnemonic,
    )
    launcher = build_launcher(ctx)
    if launcher:
        action["arguments"] = ["copy"] + action["arguments"]
        ctx.actions.run(executable = launcher, **action)
    else:
        ctx.actions.run_shell(
            command = 'set -eu; test -f "$1/$3"; mkdir -p "$2"; cp -pRL "$1/." "$2/"',
            **action
        )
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
    for file, path, selected in graph.artifacts.runtime[directory]:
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
    metadata = [ctx.actions.declare_file(ctx.label.name + ".app/" + stem + suffix) for suffix in [".deps.json", ".runtimeconfig.json"]]

    for name in graph.artifacts.runfiles_extras.get(directory, []):
        if not safe_relative_path(name) or "/" in name or name in files:
            fail("Invalid runfile metadata: " + name)
        metadata.append(ctx.actions.declare_file(ctx.label.name + ".app/" + name))

    # dotnet canonicalizes the entry point before probing for its siblings.
    # Keep the entry and tree members physical. Bazel links declared products.
    entry = ctx.actions.declare_file(ctx.label.name + ".app/" + assembly)
    original = files.pop(assembly)
    action = dict(
        inputs = [tree, original] + ([index] if index else []),
        outputs = metadata + [entry],
        arguments = [tree.path, index.path if index else "", json.encode(sorted(copies)), original.path, entry.dirname] + [f.basename for f in metadata],
        mnemonic = "MSBuildRunfilesMetadata",
    )
    launcher = build_launcher(ctx)
    if launcher:
        action["arguments"] = ["metadata"] + action["arguments"]
        ctx.actions.run(executable = launcher, **action)
    else:
        ctx.actions.run_shell(
            command = """
set -eu
unsupported() { echo "Dynamic runtime layout requires native_runfiles = False" >&2; exit 1; }
if [[ -n "$2" && "$(<"$2")" != "$3" ]]; then unsupported; fi
tree="$1" entry="$4" output="$5"
shift 5
shopt -s nullglob dotglob
entries=("$tree"/*)
[[ ${#entries[@]} = $# ]] || unsupported
for name in "$@"; do
    [[ -f "$tree/$name" ]] || unsupported
done
cp "$entry" "${entries[@]}" "$output/"
""",
            **action
        )
    files[assembly] = entry
    for f in metadata:
        files[f.basename] = f
    for row in data.to_list():
        if not safe_relative_path(row.destination) or row.destination in files:
            fail("Unsafe or conflicting runfile: " + row.destination)
        files[row.destination] = row.file
    for path in files:
        parts = path.split("/")
        for i in range(1, len(parts)):
            if "/".join(parts[:i]) in files:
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
    if ctx.attr.project:
        if assembly:
            fail("Use project or assembly, not both")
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
    for target in ctx.attr.data_paths:
        if len(target[DefaultInfo].files.to_list()) != 1 or target[DefaultInfo].files.to_list()[0].is_directory:
            fail("data_paths requires one file per label")
    data = depset([struct(file = target[DefaultInfo].files.to_list()[0], destination = path) for target, path in ctx.attr.data_paths.items()])
    automatic = (ctx.attr.automatic_runfiles and graph.artifacts and directory in graph.artifacts.runfiles_extras and
                 assembly.endswith(".dll") and supports_runfiles(ctx, test))
    if ctx.attr.native_runfiles or automatic:
        if test and ctx.attr.test_protocol != "executable":
            fail("native_runfiles requires an executable test")
        files = _native_runtime(ctx, graph, directory, assembly, data)
        return _create_executable_launcher(ctx, assembly, None, data, test, app_files = files)
    if test and ctx.attr.test_protocol in ["mtp", "vstest"] and graph.artifacts and directory in graph.artifacts.runtime and directory + "/" + assembly in graph.artifacts.files and (not windows_tools(ctx) or unified_native_tools(ctx)):
        return _create_test_protocol_launcher(
            ctx,
            ctx.toolchains[_TOOLCHAIN],
            assembly.removesuffix(".dll"),
            None,
            data,
            graph.coverage_sources,
            split_inputs = runtime_inputs(graph.artifacts, directory, "."),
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
    "automatic_runfiles": attr.bool(),
    "native_runfiles": attr.bool(doc = "Use a read-only POSIX split runtime in Bazel runfiles."),
    "graph": attr.label(providers = [MSBuildGraphInfo], mandatory = True),
    "project": attr.string(),
    "framework": attr.string(),
    "assembly": attr.string(),
    "runtime_host": attr.label(providers = [MSBuildRuntimeInfo]),
    "data_paths": attr.label_keyed_string_dict(allow_files = True),
} | _shell_launcher_attrs()

msbuild_graph_binary = rule(
    implementation = _runtime,
    attrs = _RUNTIME_ATTRS,
    executable = True,
    toolchains = ARTIFACT_TOOLCHAINS + [config_common.toolchain_type(_RUNTIME_TOOLCHAIN, mandatory = False), config_common.toolchain_type(_SHELL_TOOLCHAIN, mandatory = False)],
)

def graph_test_rule(extra_attrs = {}, **options):
    """Create the graph test rule, optionally with a producer transition.

    Args:
        extra_attrs: Additional configuration attributes.
        **options: Additional rule declaration parameters.

    Returns:
        A graph test rule.
    """
    return rule(
        implementation = _test,
        attrs = dict(_RUNTIME_ATTRS | extra_attrs, **{key: value for key, value in _TEST_OPTIONS_ATTRS.items() if key != "test_output_type"}),
        toolchains = [NATIVE_TOOLS, _TOOLCHAIN, config_common.toolchain_type(_RUNTIME_TOOLCHAIN, mandatory = False), config_common.toolchain_type(_SHELL_TOOLCHAIN, mandatory = False)],
        test = True,
        **options
    )

msbuild_graph_test = graph_test_rule()

def _layout(ctx):
    graph = ctx.attr.graph[MSBuildGraphInfo]
    directory, assembly, _kind = _project_output(graph, ctx.attr.project, ctx.attr.framework)
    for path in [directory, assembly]:
        if not safe_relative_path(path):
            fail("Graph layout requires safe workspace-relative outputs")
    output = _copy_project_output(ctx, graph, directory, assembly, ".layout", "MSBuildGraphLayout")
    return [DefaultInfo(files = depset([output])), MSBuildLayoutInfo(directory = output)]

def _combined_layout(ctx):
    graph = ctx.attr.graph[MSBuildGraphInfo]
    if not ctx.attr.projects:
        fail("Graph layout batch requires at least one configured project")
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

    if graph.artifacts:
        output = ctx.actions.declare_directory(ctx.label.name + ".layout")
        selected = []
        for prefix, _assembly, destination in selections:
            selected.extend(runtime_inputs(graph.artifacts, prefix[:-1], destination))
        compose_artifacts(ctx, output, selected, "MSBuildGraphLayout")
        return [DefaultInfo(files = depset([output])), MSBuildLayoutInfo(directory = output)]

    # Expand the declared graph tree once. One action avoids rebuilding a full
    # input sandbox for each selected project; the manifest retains file paths.
    def entries(file, expander):
        children = {child.path[len(file.path) + 1:]: child for child in expander.expand(file)}
        result = []
        for prefix, assembly, destination in selections:
            result.append(json.encode({"source": "", "path": destination, "directory": True}))
            target = "" if destination == "." else destination + "/"

            # Require the entry assembly at execution. aquery may expand args
            # before the producer tree's children are available.
            required = prefix + assembly
            result.append(json.encode({"source": file.path + "/" + required, "path": target + assembly}))
            for relative, child in children.items():
                if relative.startswith(prefix) and relative != required:
                    result.append(json.encode({"source": child.path, "path": target + relative[len(prefix):]}))
        return result

    output = ctx.actions.declare_directory(ctx.label.name + ".layout")
    request = ctx.actions.declare_file(ctx.label.name + ".layout.json")
    ctx.actions.write(request, json.encode({"output": output.path}))
    args = ctx.actions.args()
    args.use_param_file("@%s", use_always = True)
    args.set_param_file_format("multiline")
    args.add_all([graph.directory], map_each = entries, expand_directories = False, allow_closure = True)
    artifact_action(
        ctx,
        arguments = ["layout", request.path, args],
        inputs = [graph.directory, request],
        outputs = [output],
        mnemonic = "MSBuildGraphLayout",
    )
    return [DefaultInfo(files = depset([output])), MSBuildLayoutInfo(directory = output)]

msbuild_graph_layout = rule(
    implementation = _layout,
    toolchains = ARTIFACT_TOOLCHAINS,
    attrs = {
        "graph": attr.label(providers = [MSBuildGraphInfo], mandatory = True),
        "project": attr.string(mandatory = True),
        "framework": attr.string(),
    },
)

msbuild_graph_layouts = rule(
    implementation = _combined_layout,
    attrs = {
        "graph": attr.label(providers = [MSBuildGraphInfo], mandatory = True),
        "projects": attr.string_dict(mandatory = True, doc = "Configured project|framework keys mapped to layout directories; merge all selections in one action, rejecting conflicting file contents."),
    },
    toolchains = ARTIFACT_TOOLCHAINS,
)

def _output(ctx):
    restore = MSBuildGraphRestoreInfo in ctx.attr.graph
    graph = ctx.attr.graph[MSBuildGraphRestoreInfo] if restore else ctx.attr.graph[MSBuildGraphInfo]
    if graph.directory == None:
        fail("This Restore target does not expose a single output tree")
    tree = graph.directory
    if ctx.attr.intermediate:
        if restore or not graph.intermediates:
            fail("Intermediate exports require retain_intermediates = True on a Build, Pack or Publish graph")
        tree = graph.intermediates
    path = ctx.attr.path
    artifacts = graph.artifacts if not restore and not ctx.attr.intermediate else None
    if ctx.attr.project:
        if path or ctx.attr.directory or not artifacts:
            fail("Project artifact selection requires split_outputs and no path, directory or intermediate")
        key = _project_key(graph, ctx.attr.project, ctx.attr.framework)
        file = getattr(artifacts.projects[key], ctx.attr.artifact or "implementation")
        if not file:
            fail("Missing " + ctx.attr.artifact + " for " + key)
        return [DefaultInfo(files = depset([file]))]
    if ctx.attr.artifact or ctx.attr.framework:
        fail("Specify project to select an assembly artifact")
    if not safe_relative_path(path):
        fail("Graph output requires a safe workspace-relative path")
    output = ctx.actions.declare_directory(ctx.label.name + "/" + path.rsplit("/", 1)[-1]) if ctx.attr.directory else ctx.actions.declare_file(ctx.label.name + "/" + path.rsplit("/", 1)[-1])
    if artifacts and not ctx.attr.directory and path in artifacts.files:
        # Publication already validated ownership. Preserve the path export's
        # public name while depending only on the exact declared product.
        ctx.actions.symlink(output = output, target_file = artifacts.files[path])
        return [DefaultInfo(files = depset([output]))]
    if artifacts and ctx.attr.directory and path in artifacts.runtime:
        compose_artifacts(ctx, output, runtime_inputs(artifacts, path, "."), "MSBuildGraphOutput")
        return [DefaultInfo(files = depset([output]))]
    workspace = tree.path + ("/prepared" if restore else "")
    request = ctx.actions.declare_file(ctx.label.name + ".output.json")
    ctx.actions.write(request, json.encode({"contract": graph.contract.path, "workspace": workspace, "path": path, "output": output.path, "directory": ctx.attr.directory, "bazelInputs": True, "restore": restore, "target": "Restore" if restore else graph.target}))
    artifact_action(
        ctx,
        arguments = ["graph-output", request.path],
        inputs = [tree, graph.contract, request],
        outputs = [output],
        mnemonic = "MSBuildGraphOutput",
    )
    return [DefaultInfo(files = depset([output]))]

msbuild_graph_output = rule(
    implementation = _output,
    attrs = {
        "graph": attr.label(providers = [[MSBuildGraphInfo], [MSBuildGraphRestoreInfo]], mandatory = True),
        "path": attr.string(doc = "File or tree covered by contract-declared output ownership."),
        "project": attr.string(doc = "Select an individual configured Build product directly."),
        "framework": attr.string(),
        "artifact": attr.string(values = ["", "implementation", "reference", "symbols"]),
        "directory": attr.bool(default = False, doc = "Export a complete owned directory as a Bazel tree artifact."),
        "intermediate": attr.bool(default = False, doc = "Read SDK intermediate files instead of published products."),
    },
    toolchains = ARTIFACT_TOOLCHAINS,
)
