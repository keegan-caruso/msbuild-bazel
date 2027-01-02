"""Cache synchronization only when the complete source workspace is declared."""

load("//msbuild:groups.bzl", "ProjectGroupContractsInfo", "ProjectGroupInfo")
load(":artifact_tools.bzl", "managed_launcher_env", "target_sdk", "windows_launcher", "windows_target")
load(":defaults.bzl", "ACTION_ENV", "DOTNET_ISOLATED_ENV", "SINGLE_NODE_ENV", "graph_resources", "shell_env_exports", "single_node", "single_node_resources")
load(":group_metadata.bzl", "authored_paths", "group_scopes", "group_selection_errors", "source_sets")
load(":paths.bzl", "TOOLCHAIN", "quote", "runfile")
load(":providers.bzl", "MSBuildBindingInfo", "MSBuildContractInfo", "MSBuildPackageLockInfo")
load(":shell_launcher.bzl", "runfiles_prelude", "shell_default_info")

visibility(["//msbuild"])

QUALIFICATION_FLAGS = {
    "full": ["--package-build", "--resolve-references"],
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

def _bindings(ctx, qualification):
    if any([target in ctx.attr.inputs for target in ctx.attr.build_inputs]):
        fail("A producer cannot be both inputs and build_inputs")
    bound = []
    input_files = []
    producer_trees = {}
    for target, path in (ctx.attr.inputs | ctx.attr.build_inputs).items():
        files = target[DefaultInfo].files.to_list()
        if len(files) != 1:
            fail("sync inputs require exactly one file or directory tree per label")
        bound.append({"path": path, "label": str(target.label), "runfile": runfile(ctx, files[0]), "directory": files[0].is_directory, "buildOnly": target in ctx.attr.build_inputs})
        input_files.extend(files)
        if files[0].is_directory:
            producer_trees[files[0]] = True
    default_lock = ctx.attr.package_locks[0] if ctx.attr.default_package_lock else None
    additional_locks = ctx.attr.package_locks[1:] if default_lock else ctx.attr.package_locks

    # Disposable Restore already expands these archives in a private package root.
    restore = "--package-build" in QUALIFICATION_FLAGS[qualification]
    inventory = default_lock[MSBuildPackageLockInfo] if restore and default_lock and not additional_locks else None
    archives = getattr(inventory, "archive_by_directory", None)
    validations = inventory.validations if archives else depset()
    package_files = inventory.archives if archives else depset(transitive = [target[MSBuildPackageLockInfo].files for target in ctx.attr.package_locks])
    identities = {}
    package_locks = []
    default_lock_label = ctx.attr.default_package_lock or None
    for target in ctx.attr.package_locks:
        label = default_lock_label if target == default_lock else str(target.label)
        members = []
        for row in target[MSBuildPackageLockInfo].rows:
            identity = row["id"].lower() + "/" + row["version"].lower()
            if identity in identities and identities[identity] != row:
                fail("Conflicting sync package source: " + identity)
            identities[identity] = row
            members.append(identity)
        package_locks.append({"label": label, "packages": members})
    packages = [{"id": row["id"], "version": row["version"], "runfile": runfile(ctx, row["archive"] if archives else row["file"]), "archive": bool(archives)} for row in identities.values()]
    evaluation_bindings = []
    binding_files = []
    for target in ctx.attr.bindings:
        binding = target[MSBuildBindingInfo]
        tool = binding.tool
        closure = binding.tool.directory
        evaluation_bindings.append({"label": str(target.label), "property": binding.property_name, "runfiles": [runfile(ctx, closure)], "entry": tool.entry_point, "closure": True})
        binding_files.append(closure)
    manifest = ctx.actions.declare_file(ctx.label.name + ".sync-inputs.json")
    ctx.actions.write(manifest, json.encode({"inputs": bound, "packages": packages, "packageLock": default_lock_label, "bindings": evaluation_bindings, "packageLocks": package_locks}))
    files = depset(input_files + binding_files, transitive = [package_files])
    return struct(
        manifest = manifest,
        files = files,
        validations = validations,
        producer_trees = producer_trees,
        default_lock = default_lock,
        additional_locks = additional_locks,
    )

def _plan(ctx, plain_cs):
    if ctx.label.repo_name:
        fail("Cached sync requires the main workspace")
    tc = ctx.toolchains[TOOLCHAIN]
    qualification = ctx.attr.qualification_mode

    # Filegroups can hide imports from macro expansion. Only a package-free
    # contract can ask analysis to choose membership from the resolved inputs.
    if qualification == "auto":
        qualification = "membership" if plain_cs else "full"
    if qualification == "inferred" and tc.is_windows:
        fail("Inferred qualification requires direct POSIX Sync preparation")
    bindings = _bindings(ctx, qualification)
    files = bindings.files
    producer_trees = bindings.producer_trees
    stage = None
    if files:
        stage = ctx.actions.declare_file(ctx.label.name + ".sync-stage.json")
        workspace = ctx.workspace_name

        def stage_file(file):
            path = file.short_path[3:] if file.short_path.startswith("../") else workspace + "/" + file.short_path
            return json.encode({"path": path, "file": file.path, "tree": file in producer_trees})

        content = ctx.actions.args()
        content.set_param_file_format("multiline")
        content.add("[")
        content.add_joined(files, map_each = stage_file, join_with = ",", expand_directories = False, allow_closure = True, omit_if_empty = False)
        content.add("]")
        ctx.actions.write(stage, content)

    return struct(tc = tc, qualification = qualification, bindings = bindings, stage = stage)

def _metadata(ctx, plan):
    tc = plan.tc
    return dict(
        configuration = ctx.attr.configuration,
        framework = ctx.attr.framework,
        dotnet = tc.dotnet,
        sdk = tc.sdk,
        sdk_identity = tc.sdk_identity,
        sdk_version = tc.sdk_version,
        package_lock = plan.bindings.default_lock,
        restore_sources_only = not (ctx.attr.inputs or ctx.attr.build_inputs or ctx.attr.bindings or ctx.attr.package_inputs or plan.bindings.additional_locks),
        qualification_mode = plan.qualification,
    )

def _snapshot(ctx, root_only):
    files = ctx.files.srcs
    if not files:
        fail("Cached sync requires a nonempty srcs workspace snapshot")
    authored_paths(files, root_only = root_only)
    return struct(srcs = depset(files), source_set = source_sets(files), projects = ctx.attr.projects)

def prepared_sync_impl(ctx):
    """Prepare and publish both generated workspace files.

    Args:
        ctx: Rule context.

    Returns:
        Runnable publisher for the generated declarations.
    """
    _require_root(ctx)
    scope = _snapshot(ctx, root_only = True)
    plan = _plan(ctx, scope.source_set.plain_cs)
    prepared = ctx.actions.declare_directory(ctx.label.name + ".sync-prepared")
    _prepare(ctx, plan, scope, prepared, publish = True)
    return _launcher(ctx, "publish", [], prepared = prepared)

def prepared_contract_impl(ctx):
    """Produce an ordinary JSON contract from a declared source snapshot.

    Args:
        ctx: Rule context.

    Returns:
        JSON and source metadata for an ordinary graph.
    """
    scope = _snapshot(ctx, root_only = False)
    plan = _plan(ctx, scope.source_set.plain_cs)
    prepared = ctx.actions.declare_file(ctx.label.name + ".sync-prepared/graph.generated.json")
    _prepare(ctx, plan, scope, prepared)
    files = ctx.files.srcs
    return [
        DefaultInfo(files = depset([prepared])),
        coverage_common.instrumented_files_info(ctx, source_attributes = ["srcs"], extensions = ["cs"]),
        MSBuildContractInfo(
            projects = ctx.attr.projects,
            srcs = scope.srcs,
            source_set = scope.source_set,
            managed_sdk = all([path.lower().endswith((".csproj", ".proj")) for path in ctx.attr.projects]) and
                          any([file.extension.lower() == "csproj" for file in files]) and
                          not any([file.extension.lower() in ["fsproj", "vbproj", "ilproj", "vcxproj"] for file in files]),
            **_metadata(ctx, plan),
        ),
    ]

def grouped_contract_impl(ctx):
    """Produce a distinct JSON contract for each reachable project group.

    Args:
        ctx: Rule context.

    Returns:
        Scoped contracts and the metadata used for group selection.
    """
    groups = [target[ProjectGroupInfo] for target in ctx.attr.groups]
    plain_cs = all([group.source_set.plain_cs for group in groups])
    plan = _plan(ctx, plain_cs)
    scopes = group_scopes(groups)
    contracts = {
        label: _prepare_group(ctx, plan, scope)
        for label, scope in scopes.items()
    }
    output_groups = {"group_contracts": depset(contracts.values())}
    for label, scope in scopes.items():
        output_groups["group_contract_" + scope.name] = depset([contracts[label]])

    # Full Sync with no lock can evaluate custom Restore logic. Only
    # package-free membership/none and locked package builds are portable.
    package_build = "--package-build" in QUALIFICATION_FLAGS[plan.qualification]
    return [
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
            restore_mode = "partition_cached" if package_build == bool(plan.bindings.default_lock) else "inline",
            sandbox_layout = plan.qualification == "membership" and plain_cs and _sandbox_layout(scopes),
            evaluation_inputs = struct(
                mappings = ctx.file.mappings,
                inputs = [(target.label, path) for target, path in ctx.attr.inputs.items()],
                build_inputs = [(target.label, path) for target, path in ctx.attr.build_inputs.items()],
                bindings = [target.label for target in ctx.attr.bindings],
                package_locks = [target.label for target in plan.bindings.additional_locks],
                package_inputs = ctx.attr.package_inputs,
            ),
            **_metadata(ctx, plan),
        ),
    ]

def _prepare_group(ctx, plan, scope):
    group_name = scope.name.replace("%", "%25").replace("/", "%2F").replace(":", "%3A")
    prepared = ctx.actions.declare_file(ctx.label.name + ".sync-groups/" + group_name + "/graph.generated.json")
    _prepare(ctx, plan, scope, prepared, group_plan = scope.plan)
    return prepared

def _prepare(ctx, plan, scope, prepared, *, publish = False, group_plan = None):
    tc = plan.tc
    qualification = plan.qualification
    manifest = plan.bindings.manifest
    stage = plan.stage
    payload = ctx.file._runner
    source_inputs = scope.source_set.content if qualification in ["membership", "inferred"] else scope.srcs
    destination = prepared.path if publish else prepared.dirname
    flags = _sync_flags(ctx, qualification)
    if not publish:
        flags.append("--contract-only")
    environment = ACTION_ENV | DOTNET_ISOLATED_ENV | {"DOTNET_MULTILEVEL_LOOKUP": "0"}
    restricted = single_node(ctx)
    if restricted:
        environment[SINGLE_NODE_ENV] = "1"
    inputs = [manifest]
    if group_plan:
        inputs.append(group_plan)
        flags.extend(["--group-plan", group_plan])
    if stage:
        inputs.append(stage)
    if ctx.file.mappings:
        inputs.append(ctx.file.mappings)
    action = dict(
        inputs = depset(inputs, transitive = [plan.bindings.validations, source_inputs, plan.bindings.files]),
        tools = depset([tc.dotnet, payload], transitive = [tc.sdk]),
        toolchain = TOOLCHAIN,
        outputs = [prepared],
        resource_set = (single_node_resources if restricted else graph_resources) if "--resolve-references" in QUALIFICATION_FLAGS[qualification] else None,
        execution_requirements = {"block-network": "1"},
        mnemonic = "MSBuildSyncPrepare",
        progress_message = "Qualifying MSBuild group %s" % scope.name if group_plan else "Qualifying declared MSBuild graph %s" % ctx.label,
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
    arguments.add_all([destination, tc.dotnet.dirname + "/sdk/" + tc.sdk_version])
    arguments.add("--inputs", manifest)
    if stage:
        arguments.add("--stage", stage)
    if ctx.file.mappings:
        arguments.add("--mappings", ctx.file.mappings)
    arguments.add_all(scope.projects, expand_directories = False)
    arguments.add_all(flags, expand_directories = False)
    ctx.actions.run(
        executable = tc.dotnet,
        env = environment,
        arguments = [prefix, paths, arguments],
        **action,
    )

def _argument_json(value):
    return json.encode(value)

def _shell_argument_line(value):
    return quote(value) + " \\"

def _require_root(ctx):
    if ctx.label.package:
        fail("Declare Sync in the workspace root BUILD file")

def live_sync_impl(ctx):
    """Launch Sync against the live workspace.

    Args:
        ctx: Rule context.

    Returns:
        Runnable Sync launcher with declared bindings.
    """
    _require_root(ctx)
    mode = ctx.attr.qualification_mode
    bindings = _bindings(ctx, mode)
    return _launcher(
        ctx,
        "sync",
        ctx.attr.projects + _sync_flags(ctx, mode),
        manifest = bindings.manifest,
        mappings = ctx.file.mappings,
        inputs = [bindings.files, bindings.validations],
    )

def workspace_command_impl(ctx):
    """Launch an explicit workspace initialization or refresh command.

    Args:
        ctx: Rule context.

    Returns:
        Runnable workspace command.
    """
    _require_root(ctx)
    return _launcher(ctx, ctx.attr.command, ctx.attr.arguments)

def nuget_update_impl(ctx):
    """Launch the NuGet resolver without Sync preparation inputs.

    Args:
        ctx: Rule context.

    Returns:
        Runnable NuGet update launcher.
    """
    _require_root(ctx)
    tc = ctx.toolchains[TOOLCHAIN]
    sdk = target_sdk(ctx, tc, "ProjectSync launcher")
    arguments = ctx.attr.projects + ["--output", ctx.attr.output, "--configuration", ctx.attr.configuration, "--sdk-version", sdk.sdk_version]
    if ctx.attr.framework:
        arguments.extend(["--framework", ctx.attr.framework])
    return _launcher(ctx, "nuget-update", arguments, mappings = ctx.file.mappings)

def _launcher(ctx, mode, arguments, *, prepared = None, mappings = None, manifest = None, inputs = []):
    tc = ctx.toolchains[TOOLCHAIN]
    payload = ctx.file._nuget_runner if mode == "nuget-update" and tc.reuse_sdk_assemblies else ctx.file._runner
    launcher_env = managed_launcher_env(ctx, tc)
    tc = target_sdk(ctx, tc, "ProjectSync launcher")
    transitive = depset(transitive = [tc.sdk] + inputs)
    files = [tc.dotnet, payload] + [f for f in [prepared, manifest, mappings] if f]
    runner = runfile(ctx, payload) + "/ProjectSync.dll"
    if windows_target(ctx):
        request = ctx.actions.declare_file(ctx.label.name + ".launch.json")
        request_data = {
            "mode": mode,
            "portable": bool(launcher_env),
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
        return windows_launcher(ctx, request, files, transitive, outputs = depset([prepared]) if prepared else None)

    setup = []
    for name, file in [("prepared", prepared), ("inputs", manifest), ("mappings", mappings)]:
        if file:
            setup.append("resolve_runfile " + quote(runfile(ctx, file)))
            setup.append(name + '="$RULES_MSBUILD_RESOLVED_RUNFILE"')
    if mode == "sync" and single_node(ctx):
        setup.append("export %s=1" % SINGLE_NODE_ENV)
    if mode == "nuget-update":
        setup.append("""
cache_flag=--no-http-cache
for arg in "$@"; do
    case "${arg%%[=:]*}" in
        --http-cache|--no-http-cache) cache_flag=; break ;;
    esac
done
if [[ -n "$cache_flag" ]]; then
    set -- "$@" "$cache_flag"
fi""")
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
    content.add("#!/usr/bin/env bash\n" + runfiles_prelude() + """
set -euo pipefail
resolve_runfile %s
dotnet="$RULES_MSBUILD_RESOLVED_RUNFILE"
resolve_runfile %s
runner="$RULES_MSBUILD_RESOLVED_RUNFILE"
export DOTNET_ROOT="${dotnet%%/*}"
workspace="${BUILD_WORKSPACE_DIRECTORY:?Run with bazel run}"
%s
%s
exec "$dotnet" "$runner" %s""" % (quote(runfile(ctx, tc.dotnet)), quote(runner), shell_env_exports(DOTNET_ISOLATED_ENV | launcher_env), "\n".join(setup), argv) + " \\")
    content.add_all(arguments, map_each = _shell_argument_line, expand_directories = False)
    content.add(suffix + ' "$@"\n')
    ctx.actions.write(launcher, content, is_executable = True)
    return [shell_default_info(ctx, launcher, files, transitive_files = transitive, outputs = depset([prepared]) if prepared else None)]
