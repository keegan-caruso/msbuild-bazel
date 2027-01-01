"""Cache synchronization only when the complete source workspace is declared."""

load("//msbuild:groups.bzl", "ProjectGroupContractsInfo", "ProjectGroupInfo")
load(":closure.bzl", "closure_node")
load(":defaults.bzl", "ACTION_ENV", "DOTNET_ISOLATED_ENV", "SINGLE_NODE_ENV", "graph_resources", "shell_env_exports", "single_node", "single_node_resources")
load(":group_metadata.bzl", "authored_paths", "group_scopes", "group_selection_errors", "source_sets")
load(":native_tools.bzl", "managed_launcher_env", "target_sdk", "windows_launcher", "windows_tools")
load(":paths.bzl", "TOOLCHAIN", "quote", "runfile")
load(":providers.bzl", "MSBuildCompileMembershipInfo", "MSBuildContractInfo")
load(":shell_launcher.bzl", "runfiles_prelude", "shell_default_info")

QUALIFICATION_FLAGS = {
    "auto": ["--package-build", "--resolve-references"],
    "none": [],
    "restore": ["--package-build"],
    "inferred": ["--package-build", "--resolve-references", "--infer-references"],
    "membership": ["--compile-membership"],
}

def _sync_flags(ctx, qualification):
    """Collect common project synchronization options.

    Args:
        ctx: Sync rule context.
        qualification: Resolved qualification for this snapshot.

    Returns:
        ProjectSync arguments following the project list.
    """
    flags = ["--configuration", ctx.attr.configuration]
    if ctx.attr.framework:
        flags.extend(["--framework", ctx.attr.framework])
    flags.extend(QUALIFICATION_FLAGS[qualification])
    for path in ctx.attr.package_inputs:
        flags.extend(["--package-input", path])
    return flags

def _sandbox_layout(scopes):
    # Check the declared closure once at Sync. GraphBuild checks the evaluated
    # folders and actual sandbox links again before creating any outputs.
    folders = []
    for scope in scopes.values():
        for path in scope.projects:
            if "/" not in path or any([part.startswith(".") or part.lower() in ["external", "bazel-out", "bin", "obj"] for part in path.split("/")]):
                return False
            folders.append(path.rpartition("/")[0].lower() + "/")
    folders = sorted(folders)
    return not any([child.startswith(parent) for parent, child in zip(folders, folders[1:])])

def prepare_sync(ctx, tc, payload, manifest, bound_files, validations, producer_trees):
    """Create cacheable preparation and its runnable publisher.

    Args:
        ctx: Synchronization rule context.
        tc: Selected SDK toolchain.
        payload: Built ProjectSync directory.
        manifest: Producer and package bindings.
        bound_files: Producer, package and task-tool artifacts.
        validations: Package validation receipts required only by the action.
        producer_trees: Directory Files already validated as explicit Sync producers.

    Returns:
        Prepared contract, grouped contracts, or the runnable publisher.
    """
    if ctx.label.repo_name:
        fail("Cached sync requires the main workspace")

    # Filegroups and group dependencies hide authored imports from the macro.
    # The resolved source classification is shared by Sync, Restore and Build.
    groups = [target[ProjectGroupInfo] for target in ctx.attr.groups]
    files = ctx.files.srcs
    if not groups:
        if not files:
            fail("Cached sync requires a nonempty srcs workspace snapshot")
        authored_paths(files, root_only = ctx.attr._publish)
    sources = None if groups else source_sets(files)
    plain_cs = all([group.source_set.plain_cs for group in groups]) if groups else sources.plain_cs
    qualification = "membership" if ctx.attr.infer_membership and plain_cs else ctx.attr.qualification
    if qualification == "inferred" and tc.is_windows:
        fail("Inferred qualification requires direct POSIX Sync preparation")
    stage = None
    if bound_files != None:
        stage = ctx.actions.declare_file(ctx.label.name + ".sync-stage.json")
        workspace = ctx.workspace_name

        def stage_file(file):
            path = file.short_path[3:] if file.short_path.startswith("../") else workspace + "/" + file.short_path
            return json.encode({"path": path, "file": file.path, "tree": file in producer_trees})

        content = ctx.actions.args()
        content.set_param_file_format("multiline")
        content.add("[")
        content.add_joined(bound_files, map_each = stage_file, join_with = ",", expand_directories = False, allow_closure = True, omit_if_empty = False)
        content.add("]")
        ctx.actions.write(stage, content)

    metadata = dict(
        configuration = ctx.attr.configuration,
        framework = ctx.attr.framework,
        dotnet = tc.dotnet,
        sdk = tc.sdk,
        sdk_identity = tc.sdk_identity,
        sdk_version = tc.sdk_version,
        package_lock = ctx.attr.package_lock,
        restore_sources_only = not (ctx.attr.inputs or ctx.attr.build_inputs or ctx.attr.bindings or ctx.attr.package_inputs or ctx.attr.package_locks),
        compile_placeholders = qualification in ["membership", "inferred"],
    )
    if groups:
        scopes = group_scopes(groups)
        contracts = {
            label: _prepare(ctx, tc, payload, manifest, bound_files, validations, stage, scope, qualification)
            for label, scope in scopes.items()
        }
        output_groups = {"group_contracts": depset(contracts.values())}
        for label, scope in scopes.items():
            output_groups["group_contract_" + scope.name] = depset([contracts[label]])
        providers = [
            DefaultInfo(files = depset([contracts[group.label] for group in groups])),
            OutputGroupInfo(**output_groups),
            coverage_common.instrumented_files_info(ctx, dependency_attributes = ["groups"]),
            ProjectGroupContractsInfo(
                label = ctx.label,
                group = groups[0] if len(groups) == 1 else None,
                groups = tuple(groups),
                contracts = contracts,
                plans = {label: scope.plan for label, scope in scopes.items()},
                selection_errors = group_selection_errors(scopes),
                sandbox_layout = qualification == "membership" and plain_cs and _sandbox_layout(scopes),
                evaluation_inputs = struct(
                    mappings = ctx.file.mappings,
                    inputs = [(target.label, path) for target, path in ctx.attr.inputs.items()],
                    build_inputs = [(target.label, path) for target, path in ctx.attr.build_inputs.items()],
                    bindings = [target.label for target in ctx.attr.bindings],
                    package_locks = [target.label for target in ctx.attr.package_locks],
                    package_inputs = ctx.attr.package_inputs,
                ),
                **metadata,
            ),
        ]
    else:
        srcs = depset(files)
        scope = struct(srcs = srcs, source_set = sources, projects = ctx.attr.projects)
        prepared = _prepare(ctx, tc, payload, manifest, bound_files, validations, stage, scope, qualification)
        if ctx.attr._publish:
            return sync_launcher(ctx, tc, payload, prepared = prepared)
        providers = [
            DefaultInfo(files = depset([prepared])),
            coverage_common.instrumented_files_info(ctx, source_attributes = ["srcs"], extensions = ["cs"]),
            MSBuildContractInfo(
                projects = ctx.attr.projects,
                srcs = srcs,
                source_set = sources,
                source_node = closure_node(prepared, files, []),
                managed_sdk = all([path.endswith((".csproj", ".proj")) for path in ctx.attr.projects]) and
                              any([file.extension == "csproj" for file in files]) and
                              not any([file.extension.lower() in ["fsproj", "vbproj", "ilproj", "vcxproj"] for file in files]),
                **metadata,
            ),
        ]
    if qualification == "membership":
        providers.append(MSBuildCompileMembershipInfo())
    return providers

def _prepare(ctx, tc, payload, manifest, bound_files, validations, stage, scope, qualification):
    # The parameter file always includes Compile paths. Build still receives
    # each Compile file as a content input when Sync only needs membership.
    source_inputs = scope.source_set.content if qualification in ["membership", "inferred"] else scope.srcs

    # Build-time consumers need only JSON; runnable publishers retain both files.
    if ctx.attr.groups:
        group_name = scope.name.replace("%", "%25").replace("/", "%2F").replace(":", "%3A")
        directory = ctx.label.name + ".sync-groups/" + group_name
    else:
        directory = ctx.label.name + ".sync-prepared"
    if not ctx.attr._publish:
        prepared = ctx.actions.declare_file(directory + "/graph.generated.json")
        outputs = [prepared]
        destination = prepared.dirname
    else:
        prepared = ctx.actions.declare_directory(directory)
        outputs = [prepared]
        destination = prepared.path
    flags = _sync_flags(ctx, qualification)
    if not ctx.attr._publish:
        flags.append("--contract-only")
    environment = ACTION_ENV | DOTNET_ISOLATED_ENV | {"DOTNET_MULTILEVEL_LOOKUP": "0"}
    restricted = single_node(ctx)
    if restricted:
        environment[SINGLE_NODE_ENV] = "1"
    inputs = [manifest]
    if ctx.attr.groups:
        inputs.append(scope.plan)
        flags.extend(["--group-plan", scope.plan])
    if stage:
        inputs.append(stage)
    if ctx.file.mappings:
        inputs.append(ctx.file.mappings)
    action = dict(
        inputs = depset(inputs, transitive = [validations, source_inputs] + ([bound_files] if bound_files != None else [])),
        tools = depset([tc.dotnet, payload], transitive = [tc.sdk]),
        toolchain = TOOLCHAIN,
        outputs = outputs,
        resource_set = (single_node_resources if restricted else graph_resources) if "--resolve-references" in QUALIFICATION_FLAGS[qualification] else None,
        execution_requirements = {"block-network": "1"},
        mnemonic = "MSBuildSyncPrepare",
        progress_message = "Qualifying MSBuild group %s" % scope.name if ctx.attr.groups else "Qualifying declared MSBuild graph %s" % ctx.label,
    )

    # Let Bazel expand the declared file list, including on standalone
    # execution where enumerating the execroot would leak other inputs.
    paths = ctx.actions.args()
    paths.add_all(scope.srcs, expand_directories = False)
    paths.set_param_file_format("multiline")
    paths.use_param_file("%s", use_always = True)
    prefix = ctx.actions.args()
    prefix.add_all([payload], format_each = "%s/ProjectSync.dll", expand_directories = False)
    prefix.add("prepare")
    arguments = ctx.actions.args()
    arguments.add_all([destination, stage if stage else "-", manifest, ctx.file.mappings if ctx.file.mappings else "-", tc.dotnet.dirname + "/sdk/" + tc.sdk_version], expand_directories = False)
    arguments.add_all(scope.projects, expand_directories = False)
    arguments.add_all(flags, expand_directories = False)
    ctx.actions.run(
        executable = tc.dotnet,
        env = environment,
        arguments = [prefix, paths, arguments],
        **action,
    )

    return prepared

def _argument_json(value):
    return json.encode(value)

def _shell_argument_line(value):
    return quote(value) + " \\"

def sync_launcher(ctx, tc, payload, prepared = None, manifest = None, files = None, validations = None):
    """Launch a ProjectSync command with its declared runfiles.

    Args:
        ctx: Sync rule context.
        tc: SDK toolchain.
        payload: ProjectSync directory.
        prepared: Cached declarations to publish.
        manifest: Input bindings for ordinary Sync.
        files: Files referenced by the bindings.
        validations: Package validation receipts.

    Returns:
        Executable providers for Bazel run.
    """
    launcher_env = managed_launcher_env(ctx, tc)
    tc = target_sdk(ctx, tc, "ProjectSync launcher")
    if prepared:
        mode = "publish"
        arguments = []
    elif ctx.attr.nuget_update:
        mode = "nuget-update"
        arguments = ctx.attr.projects + ["--output", ctx.attr.output, "--configuration", ctx.attr.configuration, "--sdk-version", tc.sdk_version]
        if ctx.attr.framework:
            arguments.extend(["--framework", ctx.attr.framework])
    elif ctx.attr.command:
        mode = ctx.attr.command
        arguments = ctx.attr.projects
    else:
        mode = "sync"
        arguments = ctx.attr.projects + _sync_flags(ctx, ctx.attr.qualification)

    mappings = None if prepared else ctx.file.mappings
    transitive = depset(transitive = [tc.sdk] + ([files] if files != None else []) + ([validations] if validations != None else []))
    files = [tc.dotnet, payload] + [f for f in [prepared, manifest, mappings] if f]
    runner = runfile(ctx, payload) + "/ProjectSync.dll"
    tools = windows_tools(ctx)

    # The separate BuildLauncher in native-v0.1.1 predates Init and Update.
    # Check the target launcher even when a unified helper runs on the worker.
    if tools and (tools.unified or not ctx.attr.command):
        request = ctx.actions.declare_file(ctx.label.name + ".launch.json")
        request_data = {
            "mode": mode,
            "dotnet": runfile(ctx, tc.dotnet),
            "runner": runner,
            "version": tc.sdk_version,
            "singleNode": single_node(ctx),
            "mappings": runfile(ctx, mappings) if mappings else None,
            "prepared": runfile(ctx, prepared) if prepared else None,
            "inputs": runfile(ctx, manifest) if manifest else None,
        }
        content = ctx.actions.args()
        content.set_param_file_format("multiline")
        content.add(json.encode(request_data)[:-1] + ',"arguments":[')
        content.add_joined(arguments, map_each = _argument_json, join_with = ",")
        content.add("]}")
        ctx.actions.write(request, content)
        return windows_launcher(ctx, tools, request, files, transitive, outputs = depset([prepared]) if prepared else None, tool = "launcher", environment = launcher_env)

    setup = []
    for name, file in [("prepared", prepared), ("inputs", manifest), ("mappings", mappings)]:
        if file:
            setup.append("resolve_runfile " + quote(runfile(ctx, file)))
            setup.append(name + '="$RULES_MSBUILD_NATIVE_RUNFILE"')
    if mode == "sync" and single_node(ctx):
        setup.append("export %s=1" % SINGLE_NODE_ENV)
    argv = {
        "publish": 'publish "$prepared" "$workspace"',
        "nuget-update": 'nuget-update "$workspace" "$DOTNET_ROOT"',
        "init": 'init "$workspace" "$DOTNET_ROOT/sdk/"' + quote(tc.sdk_version),
        "update": 'update "$workspace" "$DOTNET_ROOT/sdk/"' + quote(tc.sdk_version),
        "sync": '"$workspace" "$DOTNET_ROOT/sdk/"' + quote(tc.sdk_version),
    }[mode]
    suffix = ""
    if mappings:
        suffix += ' --mappings "$mappings"'
    if manifest:
        suffix += ' --inputs "$inputs" --runfiles "$runfiles_context"'
    launcher = ctx.actions.declare_file(ctx.label.name)
    content = ctx.actions.args()
    content.set_param_file_format("multiline")
    content.add("#!/usr/bin/env bash\n" + runfiles_prelude(ctx) + """
set -euo pipefail
resolve_runfile %s
dotnet="$RULES_MSBUILD_RESOLVED_RUNFILE"
resolve_runfile %s
runner="$RULES_MSBUILD_NATIVE_RUNFILE"
export DOTNET_ROOT="${dotnet%%/*}"
workspace="${BUILD_WORKSPACE_DIRECTORY:?Run with bazel run}"
case "$rules_msbuild_platform" in windows) export DOTNET_ROOT="$(native_path "$DOTNET_ROOT")"; workspace="$(native_path "$workspace")" ;; esac
%s
%s
exec "$dotnet" "$runner" %s""" % (quote(runfile(ctx, tc.dotnet)), quote(runner), shell_env_exports(DOTNET_ISOLATED_ENV | launcher_env), "\n".join(setup), argv) + " \\")
    content.add_all(arguments, map_each = _shell_argument_line, expand_directories = False)
    content.add(suffix + ' "$@"\n')
    ctx.actions.write(launcher, content, is_executable = True)
    return [shell_default_info(ctx, launcher, files, transitive_files = transitive, outputs = depset([prepared]) if prepared else None)]
