"""MSBuild traversal graph actions with explicit project contracts."""

load("//msbuild:groups.bzl", "ProjectGroupContractsInfo", "ProjectGroupInfo")
load("//msbuild/private:closure.bzl", "visit_closure")
load("//msbuild/private:coverage.bzl", "merge_coverage_sources")
load(
    "//msbuild/private:defaults.bzl",
    "EXECUTION_TOOLCHAINS",
    "GraphOptionsInfo",
    "SINGLE_NODE_ENV",
    "SandboxInputsSettingInfo",
    "SingleNodeSettingInfo",
    "graph_resources",
    "single_node",
    "single_node_resources",
)
load("//msbuild/private:external_projects.bzl", "PartitionContractsInfo", "ProjectReferencesInfo", "declare_project_references", "partition_contracts", "project_boundary", "select_projects")
load("//msbuild/private:graph_artifacts.bzl", "compose_workspace", "declare_artifacts", "merge_artifacts")
load("//msbuild/private:graph_execution.bzl", "graph_environment", "run_direct_graph", "run_staged_graph")
load("//msbuild/private:graph_outputs.bzl", _graph_test_rule = "graph_test_rule", _msbuild_graph_binary = "msbuild_graph_binary", _msbuild_graph_layout = "msbuild_graph_layout", _msbuild_graph_output = "msbuild_graph_output", _msbuild_graph_test = "msbuild_graph_test", _msbuild_restore_output = "msbuild_restore_output")
load("//msbuild/private:macro.bzl", "require_static")
load("//msbuild/private:packages.bzl", "package_archive_staging")
load("//msbuild/private:partitions.bzl", "partition_targets")
load("//msbuild/private:paths.bzl", "safe_relative_path", _TOOLCHAIN = "TOOLCHAIN")
load("//msbuild/private:providers.bzl", "DeferredProjectOutputsInfo", "MSBuildBindingInfo", "MSBuildCompileMembershipInfo", "MSBuildContractInfo", "MSBuildPackageLockInfo", _MSBuildGraphInfo = "MSBuildGraphInfo", _MSBuildGraphRestoreInfo = "MSBuildGraphRestoreInfo")
load("//msbuild/private:sdk_bootstrap.bzl", "bootstrap_project")
load("//msbuild/private:sdk_identity.bzl", "same_sdk", _RunnerSdkInfo = "RunnerSdkInfo")

_APPHOST_TOOLCHAIN = Label("//msbuild:apphost_toolchain_type")

MSBuildGraphInfo = _MSBuildGraphInfo
graph_test_rule = _graph_test_rule
msbuild_graph_layout = _msbuild_graph_layout
msbuild_graph_output = _msbuild_graph_output
msbuild_restore_output = _msbuild_restore_output

msbuild_graph_test = _msbuild_graph_test
msbuild_graph_binary = _msbuild_graph_binary

def _runner(ctx):
    tc = ctx.toolchains[_TOOLCHAIN]
    output = ctx.actions.declare_directory(ctx.label.name + ".runner")
    bootstrap_project(
        ctx,
        tc.dotnet,
        ctx.file._project,
        ctx.attr._sources[DefaultInfo].files,
        [output],
        "MSBuildGraphBootstrap",
        path_map = True,
        sdk_version = tc.sdk_version,
        sdk_files = tc.managed,
        reuse_sdk_assemblies = tc.reuse_sdk_assemblies,
    )

    return [DefaultInfo(files = depset([output])), _RunnerSdkInfo(dotnet = tc.dotnet, sdk = tc.sdk, sdk_identity = tc.sdk_identity)]

msbuild_graph_runner = rule(
    implementation = _runner,
    attrs = {
        "_sources": attr.label(default = Label("//tools/GraphBuild:sources")),
        "_project": attr.label(default = Label("//tools/GraphBuild:GraphBuild.csproj"), allow_single_file = True),
    },
    toolchains = [_TOOLCHAIN],
)

def _restore_outputs(ctx, shared):
    # Keep NuGet's logical layout. Each owned project consumes its own obj
    # tree and its resolved packages, shared by File identity across groups.
    prefix = ctx.label.name + ".restore/"
    inputs = ctx.attr.project_packages
    if shared:
        # Consume each project's obj tree independently when directories do not overlap.
        inputs = {project: [] for project in ctx.attr.project_inputs}
        folders = {project.rpartition("/")[0]: True for project in inputs}
        if not inputs or "" in folders or len(folders) != len(inputs):
            return None

    # Reserve the package store before declaring any project trees. Check
    # parents against the full set so input order cannot hide a nested obj.
    directories = {}
    owners = {".nuget": "package store"} if not shared else {}
    for project in inputs:
        if not safe_relative_path(project):
            fail("Invalid Restore project: " + project)
        relative = project.rpartition("/")[0] + "/obj" if "/" in project else "obj"
        key = relative.lower()
        if key in owners:
            fail("Overlapping Restore outputs for %s and %s: %s" % (owners[key], project, relative))
        owners[key] = project
        directories[project] = relative
    for project, relative in directories.items():
        parts = relative.lower().split("/")
        for i in range(1, len(parts)):
            parent = "/".join(parts[:i])
            if parent in owners:
                fail("Overlapping Restore outputs for %s and %s: %s" % (owners[parent], project, relative))

    packages = {}
    projects = {}
    root = None
    outputs = []
    for project, paths in inputs.items():
        relative = directories[project]
        obj = ctx.actions.declare_directory(prefix + relative)
        if not root:
            root = obj.path.removesuffix("/" + relative)
        outputs.append(obj)
        for path in paths:
            if not safe_relative_path(path) or len(path.split("/")) != 2:
                fail("Invalid resolved package path: " + path)
            if path not in packages:
                packages[path] = ctx.actions.declare_directory(prefix + ".nuget/" + path)
                outputs.append(packages[path])
        projects[project] = depset([obj] + [packages[path] for path in paths])
    return struct(root = root, projects = projects, outputs = outputs)

def _sync_contract(ctx, tc):
    group = None
    if ProjectGroupContractsInfo in ctx.attr.contract:
        group = _group_contract(ctx)
        contract = group
    else:
        if ctx.attr.group:
            fail("group requires a grouped Sync contract")
        if len(ctx.files.contract) != 1 or ctx.files.contract[0].extension != "json":
            fail("msbuild_graph requires a single JSON file or a grouped contract")
        if MSBuildContractInfo not in ctx.attr.contract:
            if ctx.attr.srcs_from_contract:
                fail("msbuild_graph requires srcs for a raw JSON contract")
            return None, None
        contract = ctx.attr.contract[MSBuildContractInfo]

    kind = "Group" if group else "Contract"
    if contract.dotnet != tc.dotnet or contract.sdk_version != tc.sdk_version or not same_sdk(contract, tc):
        fail(kind + " Build and Restore require the SDK selected by Sync")
    if ctx.attr.source_root:
        fail(kind + " graphs use workspace-relative sources from Sync")
    if not ctx.attr.srcs_from_contract:
        # Legacy callers may repeat the closure explicitly. Check their files
        # against local declarations without flattening the shared source set.
        supplied = {file: False for file in ctx.files.srcs}

        def check_sources(_node, files):
            for file in files:
                if file not in supplied:
                    fail(kind + " graph srcs must match the selected closure")
                supplied[file] = True

        visit_closure([contract.source_node], check_sources)
        if not all(supplied.values()):
            fail(kind + " graph srcs must match the selected closure")
    if ctx.attr.package_lock and (not contract.package_lock or ctx.attr.package_lock.label != contract.package_lock.label):
        fail(kind + " Build and Restore require the package lock selected by Sync")
    return contract, group

def _group_contract(ctx):
    sync = ctx.attr.contract[ProjectGroupContractsInfo]
    selected = ctx.attr.group[ProjectGroupInfo] if ctx.attr.group else sync.group
    if not selected:
        fail("Select a group when using a multi-root contract: " + str(sync.label))
    if sync.plans.get(selected.label) != selected.plan:
        fail("Group %s is outside the declared groups for Sync %s" % (selected.label, sync.label))
    return struct(
        evaluation_inputs = sync.evaluation_inputs,
        group = selected,
        managed_sdk = selected.extensions.keys() == ["csproj"],
        restore_mode = "inline" if selected.multiple_frameworks or selected.custom_outputs else sync.restore_mode,
        srcs = selected.closure_srcs,
        source_node = selected.source_node,
        source_set = selected.source_set,
        contract_file = sync.contracts[selected.label],
        selection_error = sync.selection_errors.get(selected.label),
        configuration = sync.configuration,
        framework = sync.framework,
        dotnet = sync.dotnet,
        sdk = sync.sdk,
        sdk_identity = sync.sdk_identity,
        sdk_version = sync.sdk_version,
        package_lock = sync.package_lock,
        restore_sources_only = sync.restore_sources_only,
        compile_placeholders = sync.compile_placeholders,
        sandbox_layout = sync.sandbox_layout,
    )

def _portable_supported(ctx, tc):
    return ctx.attr.target == "Build" and not (
        tc.is_windows or ctx.attr.debug_source_root or ctx.attr.bindings or ctx.attr.packages or
        ctx.attr.input_paths or ctx.attr.retain_intermediates
    )

def _default_restore_mode(ctx, tc, sync, group, package_lock, generated):
    # Only defaults are execution-platform dependent. On Windows, each
    # selected graph performs its own Restore, including generated partitions.
    if tc.is_windows:
        return "inline"
    if not generated and not (sync and _portable_supported(ctx, tc) and sync.restore_sources_only and
                              sync.managed_sdk and (group or package_lock) and _RunnerSdkInfo in ctx.attr.runner):
        return "inline"
    return group.restore_mode if group else ctx.attr.restore_mode

def _resolve_restore_plan(ctx, tc, runner, prepare, sync, group, package_lock, policy):
    base_contract = group.contract_file if group else ctx.files.contract[0]
    prepared = None
    if prepare:
        mode = ctx.attr.restore_mode if policy == "explicit" else _default_restore_mode(ctx, tc, sync, group, package_lock, policy == "generated")
        if mode == "inline":
            return struct(restore_mode = mode, base_contract = base_contract)
    else:
        mode = "inline"
        if ctx.attr.restore_input:
            source = ctx.attr.restore_input[_MSBuildGraphRestoreInfo]
            mode = source.restore_mode
            if mode != "inline":
                prepared = source

    cached = mode == "partition_cached"
    shared = mode == "partition_shared"
    if (shared or cached) and sync and not sync.restore_sources_only:
        fail("cache_restore requires a contract with only authored sources and at most one default package lock")
    if cached and group:
        if group.restore_mode != mode or not group.managed_sdk:
            fail("cache_restore requires single-framework C# groups with default output paths and a matching Sync package lock")
        if not _portable_supported(ctx, tc):
            fail("cache_restore requires a POSIX group Build without custom inputs or intermediate outputs")
        if _RunnerSdkInfo not in ctx.attr.runner:
            fail("Cached group Restore requires a graph runner built with the Sync SDK")
        sdk = ctx.attr.runner[_RunnerSdkInfo]
        if sdk.dotnet != tc.dotnet or not same_sdk(sdk, tc):
            fail("Cached group Restore requires a graph runner built with the Sync SDK")
    if (shared or cached) and not group and not ctx.attr.partition_contracts and (ctx.attr.entry_projects or ctx.attr.external_projects):
        fail("cache_restore requires whole-graph Build or a partition plan")
    if cached and not group and (not package_lock or not _portable_supported(ctx, tc)):
        if not package_lock:
            if tc.is_windows:
                fail("cache_restore requires ordinary POSIX partitions with plain synchronized SDK projects")
            fail("cache_restore requires a partition plan for plain SDK projects")
        fail("cache_restore requires an ordinary POSIX Build with a synchronized package lock")
    if shared and (tc.is_windows or ctx.attr.bindings or ctx.attr.packages or ctx.attr.target != "Build" or ctx.attr.retain_intermediates or package_lock or group):
        fail("cache_restore requires ordinary POSIX partitions with plain synchronized SDK projects")
    if shared and prepare and not ctx.attr.partition_contracts and not ctx.attr.project_inputs:
        fail("cache_restore requires a partition plan for plain SDK projects")
    if prepare and (ctx.attr.external_projects or (ctx.attr.entry_projects and not ctx.attr.restore_partition)):
        fail("Project selection does not support prepared Restore")
    selected_group = group if group and not prepare and _split_outputs(ctx, group) else None
    if group and ctx.attr.external_projects and not selected_group:
        fail("external_projects requires split_outputs on an eligible group Build")
    selection = select_projects(ctx, [dep[MSBuildGraphInfo] for dep in ctx.attr.external_projects], tc, mode, group = selected_group)
    contract = selection.contract if selection else base_contract
    scope = _restore_outputs(ctx, shared) if prepare and not group and (cached and ctx.attr.project_packages or shared and not selection) else None
    if shared and not prepare and (not selection or not prepared):
        fail("cache_restore requires a partition plan")
    restore_inputs = depset()
    restore_root = None
    if prepared and getattr(prepared, "scope", None):
        if not selection:
            fail("Scoped Restore requires a project selection")

        # SDK evaluation can consume external obj files on plain graphs
        # without owned-only reference binding. Keep the full reachable set.
        required = [path for path in selection.references if shared or path not in selection.external]
        restore_inputs = depset(transitive = [prepared.scope.projects[path] for path in required])
        restore_root = prepared.scope.root
    elif prepared:
        if not prepared.directory:
            fail(mode + " requires a Restore action with declared outputs")
        restore_inputs = depset([prepared.directory])
        restore_root = prepared.directory.path
    if ctx.attr.debug_source_root and (prepare or prepared or ctx.attr.target != "Build"):
        fail("debug_source_root requires an ordinary fresh Build")
    if prepared and (prepared.contract != base_contract or prepared.runner != runner or not same_sdk(prepared, tc)):
        fail("Prepared Restore must use the graph's contract, runner and SDK")
    return struct(
        restore_mode = mode,
        selection = selection,
        base_contract = base_contract,
        contract = contract,
        scope = scope,
        prepared = prepared,
        restore_inputs = restore_inputs,
        restore_root = restore_root,
    )

def _restore_outputs_layout(ctx, scope):
    if scope:
        return struct(output = None, root = scope.root, outputs = scope.outputs, artifacts = None)
    output = ctx.actions.declare_directory(ctx.label.name + ".restore")
    return struct(output = output, root = output.path, outputs = [output], artifacts = None)

def _split_outputs(ctx, group):
    if not ctx.attr.infer_split:
        return ctx.attr.split_outputs

    # A lock alone cannot establish the standard reference boundary required
    # by the group selector. Strict inference checks it during Sync.
    return bool(group and ctx.attr.target == "Build" and not group.selection_error and
                (group.compile_placeholders or (not group.package_lock and group.source_set.plain_cs)) and
                (not group.group.direct_deps or ctx.attr.external_projects) and
                not (ctx.attr.input_paths or ctx.attr.bindings or ctx.attr.packages or ctx.attr.retain_intermediates))

def _partial_output_layouts(ctx, group):
    if not ctx.attr.select_output_layouts:
        return False
    if not group or not _split_outputs(ctx, group) or ctx.attr.target != "Build":
        fail("output_layouts requires split_outputs on a grouped Build")
    owned = {path: True for path in group.group.projects}
    selected = {}
    for path in ctx.attr.output_layouts:
        if path in selected:
            fail("Duplicate project in output_layouts: " + path)
        if path not in owned:
            fail("output_layouts requires an owned project path: " + path)
        selected[path] = True
    return len(selected) != len(owned)

def _build_outputs(ctx, selection, debug_binlog, partial_output_layouts):
    design_time = ctx.attr.target == "DesignTimeBuild"
    artifacts = None
    diagnostics = []
    intermediates = None
    prefix = ctx.label.name + ".graph/"
    report = ctx.actions.declare_file(prefix + "report.json")
    split = ctx.attr.split_outputs or getattr(selection, "group", None)
    output = None if split and (ctx.attr.skip_workspace or partial_output_layouts) else ctx.actions.declare_directory(prefix + "workspace")
    root = report.dirname
    diagnostics.append(report)
    if debug_binlog:
        diagnostics.append(ctx.actions.declare_file(prefix + "report.binlog"))
    if ctx.attr.retain_intermediates and not design_time:
        intermediates = ctx.actions.declare_directory(prefix + "intermediates")
    if split:
        artifacts = declare_artifacts(ctx, prefix, selection)
        if output:
            compose_workspace(ctx, output, artifacts)
    outputs = (artifacts.outputs if artifacts else [output]) + diagnostics + ([intermediates] if intermediates else [])
    return struct(output = output, root = root, outputs = outputs, artifacts = artifacts, diagnostics = diagnostics, intermediates = intermediates)

def _register_graph(ctx, prepare, policy = "explicit"):
    tc = ctx.toolchains[_TOOLCHAIN]
    sync, group = _sync_contract(ctx, tc)
    package_lock = sync.package_lock if sync else ctx.attr.package_lock
    partial_output_layouts = _partial_output_layouts(ctx, group) if not prepare else False
    if MSBuildCompileMembershipInfo in ctx.attr.contract and ctx.attr.target == "DesignTimeBuild":
        fail("membership contracts require Build, Pack or Publish")
    runner = ctx.attr.runner[DefaultInfo].files.to_list()
    if len(runner) != 1:
        fail("runner must provide one graph runner payload")
    plan = _resolve_restore_plan(ctx, tc, runner[0], prepare, sync, group, package_lock, policy)
    if prepare and plan.restore_mode == "inline":
        return struct(plan = plan, runner = runner, tc = tc)
    shared = plan.restore_mode == "partition_shared"
    cached = plan.restore_mode == "partition_cached"
    selection = plan.selection
    contract = plan.contract
    scope = plan.scope
    restore_inputs = plan.restore_inputs
    restore_root = plan.restore_root
    authored = [] if sync else ctx.files.srcs
    source_set = sync.source_set if sync else None
    source_inputs = depset()
    source_staging = None
    if source_set:
        placeholders = prepare and cached and sync.compile_placeholders
        whole = prepare or not selection or (group and not selection.reference_inputs)
        source_inputs = (source_set.content if placeholders else sync.srcs) if whole else source_set.build_files
        source_staging = (source_set.placeholders if placeholders else source_set.staging) if whole else source_set.build_staging

    debug_binlog = not prepare and ctx.attr.debug_binlog and ctx.attr.target != "DesignTimeBuild"
    layout = _restore_outputs_layout(ctx, scope) if prepare else _build_outputs(ctx, selection, debug_binlog, partial_output_layouts)
    root = layout.root
    outputs = layout.outputs
    artifacts = layout.artifacts

    # Direct Builds require a matching runner SDK; Bazel keys the actual SDK inputs.
    automatic = (ctx.attr.automatic_sandbox_inputs and
                 ctx.attr._sandbox_inputs_setting[SandboxInputsSettingInfo].enabled and
                 ctx.attr.target == "Build" and selection and plan.restore_mode != "prepared" and
                 # Groups need portable Restore and one standard configuration per project.
                 (group == None or (cached and group.sandbox_layout and
                                    not group.group.custom_outputs and not group.group.multiple_frameworks)) and
                 tc.runtime_identifier in ["osx-arm64", "linux-arm64", "linux-x64"] and not ctx.attr.source_root and
                 not ctx.attr.debug_source_root and (group != None or all([file.is_source and not file.is_directory and file.path == file.short_path for file in authored])))
    matching_sdk = False
    if selection and _RunnerSdkInfo in ctx.attr.runner:
        sdk = ctx.attr.runner[_RunnerSdkInfo]
        matching_sdk = sdk.dotnet == tc.dotnet and same_sdk(sdk, tc)
    direct_restore = not cached or getattr(plan.prepared, "scope", None) != None or (
        group and not package_lock and group.sandbox_layout
    )
    direct_build = not prepare and (ctx.attr.sandbox_inputs or (automatic and matching_sdk and direct_restore))
    if direct_build and not direct_restore:
        fail("sandbox_inputs with cache_restore requires synchronized per-project Restore outputs")
    coverage_sources = {}
    coverage_dependencies = [dep[MSBuildGraphInfo].coverage_sources for dep in ctx.attr.external_projects]
    prefix = ctx.attr.source_root + "/" if ctx.attr.source_root else ""
    sources = []
    args = None
    if not direct_build:
        args = {
            "dotnet": tc.dotnet.path,
            "runner": runner[0].path,
            "output": root,
            "contract": contract.path,
            "target": ctx.attr.target,
            "prepare": prepare,
            "prepared": restore_root,
            "retain": ctx.attr.retain_intermediates,
            "plan": artifacts.plan.path if artifacts else None,
            "inputs": [],
        }

    def stage(file, destination):
        if "\n" in destination or "\r" in destination:
            fail("Line break in graph staging path: " + repr(destination))
        sources.append(file)
        if args != None:
            args["inputs"].append({"source": file, "destination": destination})

    if selection:
        for destination, artifact in selection.compiler_inputs.items():
            stage(artifact, destination)
    build_inputs = {path: True for paths in ctx.attr.project_inputs.values() for path in paths} if shared and (prepare or ctx.attr.input_paths) else {}
    for path in ctx.attr.project_definitions:
        build_inputs.pop(path, None)
    compile_only = {path: True for path in ctx.attr.restore_compile_inputs} if cached and prepare and not group else {}
    for file in authored:
        if file.owner.repo_name != ctx.label.repo_name:
            fail("Graph sources from other repositories require input_paths: " + file.short_path)
        path = file.short_path.split("/", 2)[2] if file.short_path.startswith("../") else file.short_path
        if not path.startswith(prefix):
            fail("Graph source is outside source_root: " + path)
        relative = path[len(prefix):]
        if (prepare and relative in build_inputs) or (selection and relative in selection.excluded):
            continue
        if direct_build and (not file.is_source or file.path != relative or file.is_directory):
            fail("sandbox_inputs requires regular source files at their workspace paths")
        if not safe_relative_path(relative):
            fail("Graph source requires a safe workspace-relative destination: " + relative)
        if relative in compile_only:
            # Keep Exists() and Compile globs stable without keying the action on source bytes.
            args["inputs"].append({"source": "", "destination": relative})
            continue
        stage(file, relative)
        if file.extension == "cs":
            coverage_sources[relative] = file
    if source_set:
        if selection:
            coverage_sources.update({file.short_path: file for file in source_set.own_compile})
        else:
            coverage_dependencies.append(source_set.coverage)
    remapped = []
    mapped_compile = {path: True for path in ctx.attr.restore_compile_inputs} if shared and ctx.attr.input_paths else {}
    for target, relative in ctx.attr.input_paths.items():
        files = target[DefaultInfo].files.to_list()
        if len(files) != 1:
            fail("Graph input_paths requires one file or directory per label")
        if not safe_relative_path(relative):
            fail("Graph input_paths requires safe workspace-relative paths")
        if shared:
            # Sync supplies logical Compile inputs. Keep generated C# out of
            # Restore and unrelated partitions just like authored sources.
            file = files[0]
            if (file.is_source or file.is_directory or file.extension != "cs" or not file.path.startswith("bazel-out/") or
                not relative.endswith(".cs") or relative not in build_inputs or not mapped_compile.pop(relative, None) or relative in coverage_sources or
                any([part.startswith(".") or part.lower() in ["external", "bazel-out", "bin", "obj"] for part in relative.split("/")])):
                fail("cache_restore input_paths requires unique generated C# project inputs: " + relative)
            if prepare or relative in selection.excluded:
                continue
            remapped.append((file, relative))
        stage(files[0], relative)
        if files[0].extension == "cs":
            coverage_sources[relative] = files[0]
    tool_properties = {}
    for index, target in enumerate(ctx.attr.bindings):
        binding = target[MSBuildBindingInfo]
        if binding.property_name in tool_properties:
            fail("Duplicate graph tool property: " + binding.property_name)
        tool_properties[binding.property_name] = ".graph-tools/" + str(index) + "/" + binding.tool.entry_point
        closure = binding.tool.directory
        stage(closure, ".graph-tools/" + str(index))
    if tool_properties:
        bindings = ctx.actions.declare_file(ctx.label.name + ".graph-bindings.json")
        ctx.actions.write(bindings, json.encode(tool_properties))
        stage(bindings, ".graph-tools/bindings.json")

    # Portable Restore supplies the selected package store to Build.
    lock = package_lock[MSBuildPackageLockInfo] if package_lock and (not cached or prepare) else None
    packages = depset(ctx.files.packages, transitive = [lock.archives] if lock else [])
    package_staging = depset([package_archive_staging(file) for file in ctx.files.packages], transitive = [lock.archive_staging] if lock else []) if ctx.files.packages or lock and lock.rows else None

    # Certified C#-only non-AOT graphs and plain shared-restore graphs omit
    # optional SDK payloads (templates, F#, NativeAOT/ILCompiler).
    managed = ctx.attr.managed_sdk
    if ctx.attr.infer_managed:
        managed = bool(sync and sync.managed_sdk)
    elif managed and sync and not sync.managed_sdk:
        fail("managed_sdk requires C# projects without NativeAOT")
    sdk_inputs = (tc.restore if prepare else tc.managed) if managed else tc.sdk
    compiler_files = getattr(selection, "compiler_files", depset())

    # Keep the SDK payload in inputs. Registering every SDK file as a tool
    # increases analysis time for each graph action.
    action_tools = depset([tc.dotnet, runner[0]])
    action_inputs = depset(sources + [contract], transitive = [sdk_inputs, restore_inputs, compiler_files, source_inputs, packages] + ([lock.validations] if lock else []))
    if artifacts:
        action_inputs = depset([artifacts.plan], transitive = [action_inputs])

    # Bazel owns caching and keys all declared action inputs.
    action_env = graph_environment(ctx)
    if not prepare and ctx.attr.target != "DesignTimeBuild":
        apphost = ctx.toolchains[_APPHOST_TOOLCHAIN]
        if (apphost and apphost.template and apphost.sdk_version == tc.sdk_version and
            tc.runtime_identifier.startswith(("linux-", "osx-")) and tc.runtime_identifier != apphost.runtime_identifier):
            action_inputs = depset([apphost.template], transitive = [action_inputs])
            action_env["RULES_MSBUILD_GRAPH_APPHOST"] = json.encode({
                "Rid": apphost.runtime_identifier,
                "Source": apphost.template.path,
            })
    if managed:
        action_env["RULES_MSBUILD_GRAPH_MANAGED_SDK"] = "1"
    if debug_binlog:
        action_env["RULES_MSBUILD_GRAPH_BINLOG"] = "1"

    # Schedule independent partitions in Bazel instead of nesting another
    # four-node scheduler in every local partition action.
    restricted = single_node(ctx) or bool(ctx.attr.partition_contracts and selection)
    resources = single_node_resources if restricted else graph_resources
    if restricted:
        action_env[SINGLE_NODE_ENV] = "1"
    if ctx.attr.debug_source_root:
        action_env["RULES_MSBUILD_GRAPH_DEBUG_SOURCE_ROOT"] = ctx.attr.debug_source_root
    unused = artifacts.unused if artifacts else None
    if unused:
        outputs = outputs + [unused]
    exec_spec = struct(
        tc = tc,
        runner = runner[0],
        args = args,
        graph_args = ctx.attr.args + ctx.attr._graph_args[GraphOptionsInfo].values,
        root = root,
        artifacts = artifacts,
        matching_sdk = matching_sdk,
        inputs = action_inputs,
        tools = action_tools,
        outputs = outputs,
        unused = unused,
        env = action_env,
        resources = resources,
        prepare = prepare,
        remapped = remapped,
        source_staging = source_staging,
        package_staging = package_staging,
    )
    if direct_build:
        run_direct_graph(ctx, plan, exec_spec)
    else:
        run_staged_graph(ctx, plan, exec_spec)
    return struct(plan = plan, runner = runner, tc = tc, layout = layout, coverage_sources = merge_coverage_sources(coverage_sources, coverage_dependencies))

def _sync_restore_action(ctx):
    return _restore_action(ctx, policy = "sync")

def _default_restore_action(ctx):
    return _restore_action(ctx, policy = "generated")

def _restore_action(ctx, policy = "explicit"):
    action = _register_graph(ctx, prepare = True, policy = policy)
    base_contract = action.plan.base_contract
    if action.plan.restore_mode == "inline":
        return [DefaultInfo(), _MSBuildGraphRestoreInfo(restore_mode = "inline", directory = None, contract = base_contract, runner = action.runner[0], sdk = action.tc.sdk, sdk_identity = action.tc.sdk_identity)]
    return [DefaultInfo(files = depset(action.layout.outputs)), OutputGroupInfo(runner = depset(action.runner)), _MSBuildGraphRestoreInfo(restore_mode = action.plan.restore_mode, directory = action.layout.output, scope = action.plan.scope, contract = base_contract, runner = action.runner[0], sdk = action.tc.sdk, sdk_identity = action.tc.sdk_identity)]

def _prepared_build_action(ctx):
    if not ctx.attr.restore_input or ctx.attr.restore_input[_MSBuildGraphRestoreInfo].restore_mode != "prepared":
        fail("An explicit restore label requires a prepared Restore producer")
    return _build_action(ctx)

def _build_action(ctx):
    action = _register_graph(ctx, prepare = False)
    layout = action.layout
    selection = action.plan.selection
    artifacts = layout.artifacts
    output = layout.output
    intermediates = layout.intermediates
    projects = selection.outputs if selection else ctx.attr.project_outputs
    if ctx.attr.target == "Publish":
        projects = {key: values for key, values in ctx.attr.publish_outputs.items() if not selection or key in projects}
    providers = [
        DefaultInfo(files = depset(artifacts.outputs if artifacts else (layout.outputs if ctx.attr.target == "DesignTimeBuild" else [output]))),
        OutputGroupInfo(runner = depset(action.runner), workspace = depset([output] if output else []), diagnostics = depset(layout.diagnostics), intermediates = depset([intermediates] if intermediates else [])),
        MSBuildGraphInfo(target = ctx.attr.target, directory = output, boundary = project_boundary(selection, artifacts, action.plan.base_contract), artifacts = artifacts, intermediates = intermediates, contract = action.plan.contract, dotnet = action.tc.dotnet, sdk = action.tc.sdk, sdk_identity = action.tc.sdk_identity, projects = projects, coverage_sources = action.coverage_sources),
        coverage_common.instrumented_files_info(ctx, source_attributes = ["srcs", "input_paths"], dependency_attributes = ["contract", "group", "external_projects"], extensions = ["cs"]),
    ]
    if MSBuildContractInfo in ctx.attr.contract and not artifacts and ctx.attr.target in ["Build", "Publish"]:
        providers.append(DeferredProjectOutputsInfo())
    return providers

# Supplied by ProjectSync or derived while declaring the partition plan.
_GENERATED_ATTRS = {
    "infer_managed": attr.bool(),
    "infer_split": attr.bool(),
    "contract_json": attr.string(),
    "srcs_from_contract": attr.bool(),
    "automatic_sandbox_inputs": attr.bool(),
    "entry_projects": attr.string_list(doc = "Build the closure of these synchronized C# projects."),
    "project_inputs": attr.string_list_dict(),
    "srcs_scoped": attr.bool(),
    "partition_contracts": attr.label(providers = [PartitionContractsInfo]),
    "project_roots": attr.label_list(providers = [ProjectReferencesInfo]),
    "project_definitions": attr.string_list(),
    "restore_compile_inputs": attr.string_list(),
    "resolve_external_dependencies": attr.bool(),
    "reference_inputs": attr.bool(),
    "runfiles_extras": attr.string_list_dict(),
    "runtime_copies": attr.string_list_dict(doc = "Possible copy-local products per configured runtime directory."),
    "project_artifacts": attr.string_list_dict(doc = "Reference and symbol paths per configured project, empty when absent."),
}

_COMMON_GRAPH_ATTRS = _GENERATED_ATTRS | {
    "contract": attr.label(allow_files = [".json"], mandatory = True),
    "group": attr.label(providers = [ProjectGroupInfo], doc = "Group to select from a grouped Sync contract; required for multiple roots."),
    "runner": attr.label(default = Label("//tools/GraphBuild:runner"), cfg = "exec"),
    "managed_sdk": attr.bool(),
    "srcs": attr.label_list(allow_files = True),
    "bindings": attr.label_list(providers = [MSBuildBindingInfo], cfg = "exec"),
    "input_paths": attr.label_keyed_string_dict(allow_files = True),
    "packages": attr.label_list(allow_files = [".nupkg"]),
    "package_lock": attr.label(providers = [MSBuildPackageLockInfo]),
    "source_root": attr.string(),
    "_sandbox_inputs_setting": attr.label(default = Label("//msbuild:sandbox_inputs"), providers = [SandboxInputsSettingInfo]),
    "_single_node_setting": attr.label(default = Label("//msbuild:single_node"), providers = [SingleNodeSettingInfo]),
    "env": attr.string_dict(doc = "Environment for graph Build and Restore actions."),
    "args": attr.string_list(doc = "MSBuild property arguments for Build and Restore."),
    "_graph_env": attr.label(default = Label("//msbuild:env"), providers = [GraphOptionsInfo]),
    "_graph_args": attr.label(default = Label("//msbuild:args"), providers = [GraphOptionsInfo]),
    "sandbox_inputs": attr.bool(doc = "Direct source reads in a local Bazel sandbox for plain SDK or qualified locked partitions."),
    "debug_source_root": attr.string(doc = "Opt-in absolute local source directory recorded in Debug PDBs for local debugging/hot reload. This changes metadata only; compilation still reads declared staged inputs."),
    "external_projects": attr.label_list(providers = [MSBuildGraphInfo], doc = "Prebuilt graph targets supplying project references."),
    "project_outputs": attr.string_list_dict(),
    "split_outputs": attr.bool(doc = "Publish Build assemblies separately and compose the full workspace on request."),
    "publish_outputs": attr.string_list_dict(),
    "retain_intermediates": attr.bool(doc = "Expose SDK intermediates in the intermediates output group."),
    "debug_binlog": attr.bool(default = False, doc = "Include an MSBuild binary log in diagnostics for Build, Pack or Publish. Logs can contain sensitive data."),
    "target": attr.string(default = "Build", values = ["Build", "Pack", "Publish", "DesignTimeBuild"]),
}

_BUILD_ATTRS = {
    "restore_input": attr.label(providers = [_MSBuildGraphRestoreInfo]),
    "skip_workspace": attr.bool(),
    "select_output_layouts": attr.bool(),
    "output_layouts": attr.string_list(doc = "Owned projects whose complete output directories are published."),
}

_RESTORE_ATTRS = {
    "restore_mode": attr.string(default = "prepared", values = ["prepared", "partition_shared", "partition_cached"]),
    "project_packages": attr.string_list_dict(),
    "restore_partition": attr.string(),
}

def _build_rule(implementation):
    return rule(
        implementation = implementation,
        attrs = _COMMON_GRAPH_ATTRS | _BUILD_ATTRS,
        toolchains = [_TOOLCHAIN, config_common.toolchain_type(_APPHOST_TOOLCHAIN, mandatory = False)] + EXECUTION_TOOLCHAINS,
    )

_msbuild_graph = _build_rule(_build_action)
_prepared_graph = _build_rule(_prepared_build_action)

def _restore_rule(implementation):
    return rule(
        implementation = implementation,
        attrs = _COMMON_GRAPH_ATTRS | _RESTORE_ATTRS,
        toolchains = [_TOOLCHAIN] + EXECUTION_TOOLCHAINS,
    )

graph_restore_rule = _restore_rule(_restore_action)
_default_restore_rule = _restore_rule(_default_restore_action)
_sync_restore_rule = _restore_rule(_sync_restore_action)

def _partitioned_graph_impl(ctx):
    parts = ctx.attr.parts
    graphs = [part[MSBuildGraphInfo] for part in parts]
    projects = {}
    for graph in graphs:
        if graph.boundary.contract != ctx.file.contract or graph.dotnet != graphs[0].dotnet or not same_sdk(graph, graphs[0]):
            fail("Partitions must share a synchronized contract and SDK")
        if ctx.attr.target != "Publish" or graph.target == "Publish":
            projects.update(graph.projects)
    if projects != ctx.attr.project_outputs:
        fail("Partition outputs do not cover the synchronized graph")

    # Forward the original files. Only an explicit request for the workspace
    # should depend on every project through a composition action.
    artifacts = merge_artifacts([graph.artifacts for graph in graphs])
    workspace = ctx.actions.declare_directory(ctx.label.name + ".graph/workspace")
    compose_workspace(ctx, workspace, artifacts)
    return [
        DefaultInfo(files = depset(transitive = [part[DefaultInfo].files for part in parts])),
        OutputGroupInfo(
            runner = parts[0][OutputGroupInfo].runner,
            workspace = depset([workspace]),
            diagnostics = depset(transitive = [part[OutputGroupInfo].diagnostics for part in parts]),
            intermediates = depset(),
        ),
        MSBuildGraphInfo(
            target = ctx.attr.target,
            directory = workspace,
            boundary = None,
            artifacts = artifacts,
            intermediates = None,
            contract = ctx.file.contract,
            dotnet = graphs[0].dotnet,
            sdk = graphs[0].sdk,
            sdk_identity = graphs[0].sdk_identity,
            projects = projects,
            coverage_sources = merge_coverage_sources({}, [graph.coverage_sources for graph in graphs]),
        ),
        coverage_common.instrumented_files_info(ctx, dependency_attributes = ["parts"]),
    ]

_partitioned_graph = rule(
    implementation = _partitioned_graph_impl,
    attrs = {
        "parts": attr.label_list(providers = [MSBuildGraphInfo], allow_empty = False),
        "target": attr.string(mandatory = True),
        "contract": attr.label(allow_single_file = True, mandatory = True),
        "project_outputs": attr.string_list_dict(mandatory = True),
    },
    toolchains = [_TOOLCHAIN],
)

def _manual_attrs(attrs):
    tags = list(attrs.get("tags", []))
    if "manual" not in tags:
        tags.append("manual")
    return attrs | {"tags": tags}

def _restore_attrs(attrs):
    return _manual_attrs({key: value for key, value in attrs.items() if key not in _BUILD_ATTRS})

def _whole_graph(name, attrs, output_layouts, declare, restore_compile_inputs = [], build = _msbuild_graph):
    attrs["select_output_layouts"] = output_layouts != None
    attrs["output_layouts"] = output_layouts if output_layouts != None else []
    attrs["srcs_from_contract"] = "srcs" not in attrs
    if declare:
        _declare_cached_restore(name, attrs, restore_compile_inputs, declare)
    build(name = name, **attrs)

def _declare_cached_restore(name, attrs, restore_compile_inputs, declare, project_packages = {}):
    restore_attrs = _restore_attrs(attrs)
    restore_attrs.pop("entry_projects", None)
    restore_attrs.pop("external_projects", None)
    declare(name = name + "_restore", restore_mode = "partition_cached", project_packages = project_packages, restore_compile_inputs = restore_compile_inputs, **restore_attrs)
    attrs["restore_input"] = ":" + name + "_restore"

def msbuild_graph(name, contract, *, managed_sdk = None, cache_restore = None, split_outputs = None, output_layouts = None, **kwargs):
    """Build a JSON contract or a selected project group.

    Args:
      name: Graph target exposed to consumers.
      contract: JSON file (requires srcs) or msbuild_contract supplying srcs and package_lock.
      managed_sdk: Restrict SDK inputs to managed components. Inferred for declared C# projects.
      cache_restore: Cache offline Restore separately for eligible groups and locked graphs.
      split_outputs: Publish individual build products for eligible group builds.
      output_layouts: Owned project paths to publish on split grouped builds. None keeps all.
      **kwargs: Graph inputs, target, group selection and common Bazel attributes.
    """
    if "runner" in kwargs:
        fail("msbuild_graph selects the graph runner automatically. Remove runner.")
    if "sandbox_inputs" in kwargs:
        fail("Use the --@rules_msbuild//msbuild:sandbox_inputs build flag")
    graph_for_testing(name, contract, managed_sdk = managed_sdk, cache_restore = cache_restore, split_outputs = split_outputs, output_layouts = output_layouts, **kwargs)

def graph_for_testing(name, contract, *, managed_sdk = None, cache_restore = None, split_outputs = None, output_layouts = None, **kwargs):
    """Common graph declaration with overrides for repository tests.

    Args:
      name: Graph target name.
      contract: JSON file or contract label.
      managed_sdk: Optional managed input override.
      cache_restore: Optional Restore caching override.
      split_outputs: Optional publication override.
      output_layouts: Optional complete layout selection.
      **kwargs: Additional graph options including the test runner.
    """
    require_static(cache_restore = cache_restore)
    for key in kwargs:
        if key in _GENERATED_ATTRS or key in _BUILD_ATTRS or key == "restore":
            fail("msbuild_graph does not accept %s. Use a synchronized app_graph or a project group." % key)
    attrs = dict(
        kwargs,
        contract = contract,
        managed_sdk = managed_sdk,
        infer_managed = managed_sdk == None,
        split_outputs = split_outputs,
        infer_split = split_outputs == None,
        automatic_sandbox_inputs = "sandbox_inputs" not in kwargs and cache_restore == True,
    )
    declare = _sync_restore_rule if cache_restore == None else (graph_restore_rule if cache_restore else None)
    _whole_graph(name, attrs, output_layouts, declare)

def msbuild_graph_generated(name, partitions = None, automatic_partitions = None, output_layouts = None, prepared_restore = None, **kwargs):
    """Internal entry point for ProjectSync-generated graph declarations.

    Args:
      name: Graph target exposed to consumers.
      partitions: Explicit project groups, "auto" for the synchronized plan, or None.
      automatic_partitions: Optional ownership dictionary supplied by ProjectSync.
      output_layouts: Owned projects to publish on split grouped builds.
      prepared_restore: Explicit Restore source and producer inputs.
      **kwargs: Graph configuration and synchronized metadata.
    """
    cache_restore = kwargs.pop("cache_restore", False)
    require_static(partitions = partitions, cache_restore = cache_restore, entry_projects = kwargs.get("entry_projects"))
    declare = _default_restore_rule if cache_restore == None else (graph_restore_rule if cache_restore else None)
    if prepared_restore != None and kwargs.get("restore"):
        fail("Only one prepared Restore input may be declared")
    if (prepared_restore != None or kwargs.get("restore")) and declare:
        fail("Prepared Restore cannot be combined with cache_restore")
    if prepared_restore != None:
        restore_attrs = {key: kwargs[key] for key in ["runner", "contract", "managed_sdk", "bindings", "package_lock", "env", "args", "tags", "testonly", "target_compatible_with", "exec_compatible_with"] if key in kwargs}
        _default_restore_rule(
            name = name + "_restore",
            restore_mode = "prepared",
            srcs = prepared_restore.sources,
            input_paths = prepared_restore.input_paths,
            **restore_attrs,
        )
        if not kwargs.get("debug_source_root"):
            kwargs["restore"] = ":" + name + "_restore"
    if partitions != None:
        # These values control the target graph and the per-partition globs.
        require_static(
            automatic_partitions = automatic_partitions,
            target = kwargs.get("target"),
            restore = kwargs.get("restore"),
            retain_intermediates = kwargs.get("retain_intermediates"),
            external_projects = kwargs.get("external_projects"),
            project_references = kwargs.get("project_references"),
            shared_srcs = kwargs.get("shared_srcs"),
            project_compile_globs = kwargs.get("project_compile_globs"),
            project_inputs = kwargs.get("project_inputs"),
            project_definitions = kwargs.get("project_definitions"),
            source_root = kwargs.get("source_root"),
            input_paths = kwargs.get("input_paths"),
        )
        if declare:
            require_static(package_lock = kwargs.get("package_lock"))
    elif kwargs.get("entry_projects"):
        require_static(project_references = kwargs.get("project_references"), contract_json = kwargs.get("contract_json"))
    target_roots = kwargs.pop("target_roots", {})
    requested_target = kwargs.get("target", "Build")
    target_entries = target_roots.get(requested_target, []) if target_roots else []
    if partitions == "auto":
        if kwargs.get("entry_projects") or kwargs.get("external_projects"):
            fail("partitions cannot be combined with entry_projects or external_projects")
        partitions = None
        if ((requested_target == "Build" or target_entries) and kwargs.get("project_references") and
            not kwargs.get("restore") and not kwargs.get("retain_intermediates")):
            # A small graph may stay whole. Keep artifact-aware consumers
            # working when a later sync moves across that threshold.
            kwargs["split_outputs"] = True
            partitions = automatic_partitions
    targets = partition_targets(name, partitions, kwargs, target_entries) if partitions != None else None
    references = kwargs.pop("project_references", {})
    entries = kwargs.get("entry_projects", [])
    labels = declare_project_references(name, references) if targets or entries else {}
    project_packages = kwargs.pop("project_packages", {})
    restore_compile_inputs = kwargs.pop("restore_compile_inputs", [])
    shared_srcs = kwargs.pop("shared_srcs", None)
    project_compile_globs = kwargs.pop("project_compile_globs", {})
    contract_json = kwargs.pop("contract_json", "")
    if targets == None:
        if entries:
            kwargs["project_roots"] = [labels[path] for path in entries if path in labels]
            if contract_json:
                kwargs["contract_json"] = contract_json
        build = _msbuild_graph
        if "restore" in kwargs:
            kwargs["restore_input"] = kwargs.pop("restore")
            if prepared_restore == None and kwargs["restore_input"] != None:
                build = _prepared_graph
        _whole_graph(name, kwargs, output_layouts, declare, restore_compile_inputs, build)
        return

    if output_layouts != None:
        fail("output_layouts requires a split grouped Build")
    kwargs["srcs_from_contract"] = "srcs" not in kwargs
    shared = declare != None and not kwargs.get("package_lock")
    if shared:
        kwargs.setdefault("managed_sdk", True)
    if declare and not shared:
        _declare_cached_restore(name, kwargs, restore_compile_inputs, declare, project_packages)
    if shared and kwargs.get("input_paths"):
        kwargs["restore_compile_inputs"] = restore_compile_inputs
    definitions_set = {path: True for path in kwargs.get("project_definitions", [])}
    project_inputs_map = kwargs.get("project_inputs", {})
    glob_excludes = ["**/bin/**/*.cs", "**/obj/**/*.cs", "**/bazel-*/**/*.cs", "**/.*/**/*.cs", "**/.*"]

    # Disconnected groups have no common Restore work. Reuse each group's
    # selected contract and let Bazel cache its NuGet walk independently.
    independent = shared and len(targets) > 1 and not any([
        part["external_projects"]
        for part in targets.values()
    ])
    if shared and not independent:
        partition_restore = _restore_attrs(kwargs)
        if shared_srcs != None and not kwargs.get("source_root") and not kwargs.get("input_paths"):
            # Glob-only sources belong to Build. Keep explicitly shared and project inputs even if a glob matches them.
            scoped = {path: True for path in shared_srcs}
            for paths in project_inputs_map.values():
                for path in paths:
                    scoped[path] = True
            partition_restore["srcs"] = sorted(scoped)
        declare(name = name + "_partition_restore", restore_mode = "partition_shared", **partition_restore)
        kwargs["restore_input"] = ":" + name + "_partition_restore"

    # Project the authoritative contract once. Each Build keys only its own file.
    partition_contracts(
        name = name + "__contracts",
        coordinated = bool(target_entries),
        packaging = requested_target in ["Pack", "Publish"],
        owners = {name + "__" + group: projects for group, projects in partitions.items()},
        entries = {target: part["entry_projects"] for target, part in targets.items()},
        project_roots = [labels[path] for part in targets.values() for path in part["entry_projects"]],
        contract_json = contract_json,
        tags = ["manual"],
        visibility = ["//visibility:private"],
        **{key: kwargs[key] for key in ["contract", "project_outputs", "project_artifacts", "reference_inputs", "resolve_external_dependencies", "testonly", "target_compatible_with", "exec_compatible_with"] if key in kwargs},
    )
    products = kwargs["project_outputs"]
    if requested_target == "Publish":
        published = {path: True for path in target_entries}
        products = {key: value for key, value in kwargs["publish_outputs"].items() if key.split("|")[0] in published}
        kwargs["publish_outputs"] = products
    kwargs["partition_contracts"] = ":" + name + "__contracts"
    for target, selection in targets.items():
        owned_projects = selection.pop("_owned_projects")
        external_paths = selection.pop("_external_paths")
        roots = [labels[path] for path in selection["entry_projects"]]
        attrs = _manual_attrs(kwargs | selection)
        restore_attrs = attrs
        if shared_srcs != None and not kwargs.get("source_root") and not kwargs.get("input_paths"):
            scoped = {path: True for path in shared_srcs}
            compile_sources = {}
            for project in owned_projects:
                globs = project_compile_globs.get(project, [])
                for path in project_inputs_map.get(project, []):
                    scoped[path] = True
                if globs:
                    for matched in native.glob(globs, exclude = glob_excludes, allow_empty = True):
                        compile_sources[matched] = True
            for project in external_paths:
                for path in project_inputs_map.get(project, []):
                    if path in definitions_set:
                        scoped[path] = True
            attrs["srcs_scoped"] = True
            if independent:
                # Glob-only sources belong to Build. Keep explicitly shared inputs even if a glob matches them.
                restore_attrs = dict(attrs, srcs = sorted(scoped))
            attrs["srcs"] = sorted(scoped | compile_sources)
        if independent:
            declare(name = target + "__restore", restore_mode = "partition_shared", restore_partition = target, project_roots = roots, **_restore_attrs(restore_attrs))
            attrs["restore_input"] = ":" + target + "__restore"
        if attrs.get("srcs_scoped"):
            attrs["project_inputs"] = {}
        _msbuild_graph(name = target, project_roots = roots, skip_workspace = True, **attrs)
    _partitioned_graph(
        name = name,
        target = requested_target,
        parts = [":" + target for target in targets],
        contract = kwargs["contract"],
        project_outputs = products,
        **{key: kwargs[key] for key in ["tags", "visibility", "testonly", "target_compatible_with", "exec_compatible_with"] if key in kwargs},
    )
