"""MSBuild traversal graph actions with explicit project contracts."""

load("//msbuild/private:defaults.bzl", "EXECUTION_TOOLCHAINS", "SINGLE_NODE_ENV", "graph_resources", "single_node", "single_node_resources", "stable_paths")
load("//msbuild/private:external_projects.bzl", "PartitionContractsInfo", "ProjectReferencesInfo", "declare_project_references", "partition_contracts", "project_boundary", "select_projects")
load("//msbuild/private:graph_artifacts.bzl", "compose_artifacts", "compose_workspace", "declare_artifacts", "merge_artifacts", "runtime_inputs")
load("//msbuild/private:native_tools.bzl", "NATIVE_TOOLS", "artifact_action", "build_launcher")
load("//msbuild/private:partitions.bzl", "partition_targets")
load("//msbuild/private:paths.bzl", _RUNTIME_TOOLCHAIN = "RUNTIME_TOOLCHAIN", _TOOLCHAIN = "TOOLCHAIN")
load("//msbuild/private:project_launch.bzl", "supports_runfiles", _create_executable_launcher = "create_executable_launcher", _create_test_protocol_launcher = "create_test_protocol_launcher")
load("//msbuild/private:providers.bzl", "MSBuildBindingInfo", "MSBuildLayoutInfo", "MSBuildPackageLockInfo", "MSBuildRuntimeInfo")
load("//msbuild/private:sdk_bootstrap.bzl", "bootstrap_project")
load("//msbuild/private:shell_launcher.bzl", _SHELL_TOOLCHAIN = "SHELL_TOOLCHAIN", _shell_launcher_attrs = "shell_launcher_attrs")
load("//msbuild/private:test_options.bzl", _TEST_OPTIONS_ATTRS = "TEST_OPTIONS_ATTRS", _validate_test = "validate_test")

MSBuildGraphInfo = provider("A declared MSBuild graph workspace and its execution SDK.", fields = {"boundary": "Configured project producers for external Build references", "target": "Requested MSBuild target", "directory": "Published products rooted at workspace-relative paths", "artifacts": "Optional configured Build artifacts and logical paths", "intermediates": "Optional SDK intermediate tree", "contract": "Declared graph output ownership", "dotnet": "Execution host", "sdk": "Declared SDK files", "projects": "Configured project runtime outputs", "coverage_sources": "Declared workspace source paths mapped to Bazel files"})

def _safe_relative_path(path):
    return not path.startswith("/") and "\\" not in path and not any([part in ["", ".", ".."] for part in path.split("/")])

def _project_key(graph, project, framework):
    candidates = [key for key in graph.projects if key.split("|")[0] == project and (not framework or key.split("|")[1] == framework)]
    if len(candidates) != 1:
        fail("Select one generated project/framework with project and framework: " + project)
    return candidates[0]

def _project_output(graph, project, framework):
    return graph.projects[_project_key(graph, project, framework)]

_RunnerSdkInfo = provider("The runner toolchain identity.", fields = ["dotnet", "files"])

def _runner(ctx):
    tc = ctx.toolchains["//msbuild:toolchain_type"]
    output = ctx.actions.declare_directory(ctx.label.name + ".runner")
    bootstrap_project(
        ctx,
        tc.dotnet,
        ctx.file._project,
        depset(ctx.files._sources, transitive = [tc.managed]),
        [output],
        "MSBuildGraphBootstrap",
        path_map = True,
        launcher = build_launcher(ctx),
        reuse_sdk_assemblies = tc.reuse_sdk_assemblies,
    )

    return [DefaultInfo(files = depset([output])), _RunnerSdkInfo(dotnet = tc.dotnet, files = tc.sdk)]

msbuild_graph_runner = rule(
    implementation = _runner,
    attrs = {
        "_sources": attr.label(default = "//tools/GraphBuild:sources"),
        "_project": attr.label(default = "//tools/GraphBuild:GraphBuild.csproj", allow_single_file = True),
    },
    toolchains = [NATIVE_TOOLS, "//msbuild:toolchain_type"],
)

MSBuildGraphRestoreInfo = provider("An explicitly declared offline Restore artifact.", fields = ["directory", "contract", "runner", "sdk", "scope"])

def _restore_outputs(ctx):
    # Keep NuGet's logical layout. Each owned project consumes its own obj
    # tree and its resolved packages, shared by File identity across groups.
    prefix = ctx.label.name + ".restore/"
    inputs = ctx.attr.project_packages
    if ctx.attr.share_restore:
        # A plain SDK Restore has no package marker. Each project's obj tree
        # can be consumed independently when the directories do not overlap.
        inputs = {project: [] for project in ctx.attr.project_inputs}
        folders = {project.rpartition("/")[0]: True for project in inputs}
        if not inputs or "" in folders or len(folders) != len(inputs) or any(["/" in folder for folder in folders]):
            return None
    marker = ctx.actions.declare_file(prefix + "managed-libraries") if ctx.attr.cache_restore else None
    packages = {}
    projects = {}
    root = marker.dirname if marker else None
    outputs = [marker] if marker else []
    for project, paths in inputs.items():
        if not _safe_relative_path(project):
            fail("Invalid Restore project: " + project)
        relative = "/".join(project.split("/")[:-1] + ["obj"])
        obj = ctx.actions.declare_directory(prefix + relative)
        if not root:
            root = obj.path.removesuffix("/" + relative)
        outputs.append(obj)
        for path in paths:
            if not _safe_relative_path(path) or len(path.split("/")) != 2:
                fail("Invalid resolved package path: " + path)
            if path not in packages:
                packages[path] = ctx.actions.declare_directory(prefix + ".nuget/" + path)
                outputs.append(packages[path])
        projects[project] = depset([obj] + [packages[path] for path in paths])
    return struct(root = root, marker = marker, projects = projects, outputs = outputs)

def _graph_action(ctx, prepare = False):
    tc = ctx.toolchains["//msbuild:toolchain_type"]
    runner = ctx.attr.runner[DefaultInfo].files.to_list()
    if len(runner) != 1:
        fail("runner must provide one graph runner payload")
    linux_stable_paths = stable_paths(ctx) if ctx.attr.automatic_stable_paths else ctx.attr.linux_stable_paths
    if ctx.attr.debug_source_root and prepare:
        fail("debug_source_root requires an ordinary fresh Build")

    # Stable Linux and Windows retain private staging with per-action Restore.
    # Use the execution platform here, never the target platform at macro time.
    per_partition = ctx.attr.automatic_restore and (linux_stable_paths or tc.is_windows)
    cached = ctx.attr.cache_restore and not per_partition
    if cached and (not ctx.attr.package_lock or ctx.attr.target != "Build" or tc.is_windows or linux_stable_paths or
                   ctx.attr.bindings or ctx.attr.packages or ctx.attr.input_paths or ctx.attr.restore or
                   ctx.attr.share_restore or ctx.attr.retain_intermediates):
        fail("cache_restore requires an ordinary POSIX Build with a synchronized package lock")
    shared = ctx.attr.share_restore
    if shared and (tc.is_windows or linux_stable_paths or ctx.attr.restore or ctx.attr.bindings or ctx.attr.packages or ctx.attr.package_lock or ctx.attr.input_paths):
        fail("share_restore requires ordinary POSIX partitions with plain synchronized SDK projects")
    if prepare and (per_partition or (not linux_stable_paths and ctx.attr.optional_restore)):
        return [DefaultInfo(), MSBuildGraphRestoreInfo(directory = None, contract = ctx.file.contract, runner = runner[0], sdk = tc.sdk)]
    if prepare and (ctx.attr.external_projects or (ctx.attr.entry_projects and not ctx.attr.restore_partition)):
        fail("Project selection does not support prepared Restore")
    selection = select_projects(ctx, [dep[MSBuildGraphInfo] for dep in ctx.attr.external_projects], runner[0], tc)
    contract = selection.contract if selection else ctx.file.contract
    design_time = ctx.attr.target == "DesignTimeBuild"
    artifacts = None
    diagnostics = []
    intermediates = None
    scope = _restore_outputs(ctx) if prepare and (cached and ctx.attr.project_packages or shared and not selection) else None
    if scope:
        output = None
        root = scope.root
        outputs = scope.outputs
    elif prepare:
        output = ctx.actions.declare_directory(ctx.label.name + ".restore")
        root = output.path
        outputs = [output]
    else:
        prefix = ctx.label.name + ".graph/"
        output = ctx.actions.declare_directory(prefix + "workspace")
        root = output.dirname
        diagnostics.append(ctx.actions.declare_file(prefix + "report.json"))
        if ctx.attr.profile_build and not design_time:
            diagnostics.append(ctx.actions.declare_file(prefix + "report.binlog"))
        if ctx.attr.retain_intermediates and not design_time:
            intermediates = ctx.actions.declare_directory(prefix + "intermediates")
        if ctx.attr.split_outputs:
            artifacts = declare_artifacts(ctx, prefix, selection)
            compose_workspace(ctx, output, artifacts)
        outputs = (artifacts.outputs if artifacts else [output]) + diagnostics + ([intermediates] if intermediates else [])
    restore = ctx.attr.partition_assets if shared or cached else ctx.attr.restore
    prepared = restore[MSBuildGraphRestoreInfo] if restore else None
    if shared and not prepare and (not selection or not prepared):
        fail("share_restore requires a partition plan")
    restore_inputs = depset()
    restore_root = "-"
    if prepared and getattr(prepared, "scope", None):
        if not selection:
            fail("Scoped Restore requires a project selection")

        # SDK evaluation can consume external obj files on plain graphs
        # without owned-only reference binding. Keep the full reachable set.
        required = [path for path in selection.references if shared or path not in selection.external]
        restore_inputs = depset([prepared.scope.marker] if prepared.scope.marker else [], transitive = [prepared.scope.projects[path] for path in required])
        restore_root = prepared.scope.root
    elif prepared and prepared.directory:
        restore_inputs = depset([prepared.directory])
        restore_root = prepared.directory.path
    else:
        prepared = None
    if cached and not prepare and not prepared:
        fail("cache_restore requires a Restore action")
    if ctx.attr.debug_source_root and (prepare or prepared or linux_stable_paths or ctx.attr.target != "Build"):
        fail("debug_source_root requires an ordinary fresh Build")
    if prepare and prepared:
        fail("Restore preparation cannot consume another Restore artifact")
    if (prepare or prepared) and not (shared or cached or linux_stable_paths):
        fail("Prepared Restore requires linux_stable_paths for relocation")
    if prepared and (prepared.contract != ctx.file.contract or prepared.runner != runner[0] or sorted([file.path for file in prepared.sdk.to_list()]) != sorted([file.path for file in tc.sdk.to_list()])):
        fail("Prepared Restore must use the graph's contract, runner and SDK")

    # Direct Builds require a matching runner SDK; Bazel keys the actual SDK inputs.
    portable_partition = selection and not linux_stable_paths
    automatic = (ctx.attr.automatic_sandbox_inputs and selection and (shared or cached) and
                 tc.runtime_identifier == "osx-arm64" and not ctx.attr.source_root and
                 not ctx.attr.debug_source_root and all([file.is_source and not file.is_directory and file.path == file.short_path for file in ctx.files.srcs]))
    matching_sdk = False
    if portable_partition and _RunnerSdkInfo in ctx.attr.runner:
        sdk = ctx.attr.runner[_RunnerSdkInfo]
        matching_sdk = sdk.dotnet == tc.dotnet and (sdk.files == tc.sdk or sdk.files.to_list() == tc.sdk.to_list())
    direct_build = not prepare and (ctx.attr.sandbox_inputs or (automatic and matching_sdk and (shared or getattr(prepared, "scope", None) != None)))
    coverage_sources = {}
    prefix = ctx.attr.source_root + "/" if ctx.attr.source_root else ""
    sources = []
    args = None
    if not direct_build:
        args = ctx.actions.args()
        args.add_all([tc.dotnet.path, runner[0].path, root, contract.path, ctx.attr.target, "1" if linux_stable_paths else "0", ctx.file._linux_stable_paths.path if linux_stable_paths else "-", "prepare" if prepare else "action", restore_root, "1" if ctx.attr.profile_build else "0", "1" if ctx.attr.retain_intermediates else "0", artifacts.plan.path if artifacts else "-"])

    def stage(file, destination):
        # The native launcher reads one argument per line.
        if "\n" in destination or "\r" in destination:
            fail("Line break in graph staging path: " + repr(destination))
        sources.append(file)
        if args != None:
            args.add_all([file.path, destination])

    if selection:
        for destination, artifact in selection.compiler_inputs.items():
            stage(artifact, destination)
    build_inputs = {path: True for paths in ctx.attr.project_inputs.values() for path in paths} if shared and prepare else {}
    for path in ctx.attr.project_definitions:
        build_inputs.pop(path, None)
    compile_only = {path: True for path in ctx.attr.restore_compile_inputs} if cached and prepare else {}
    for file in ctx.files.srcs:
        if file.owner.repo_name != ctx.label.repo_name:
            fail("Graph sources from other repositories require input_paths: " + file.short_path)
        path = file.short_path.split("/", 2)[2] if file.short_path.startswith("../") else file.short_path
        if not path.startswith(prefix):
            fail("Graph source is outside source_root: " + path)
        relative = path[len(prefix):]
        if relative in build_inputs or (selection and relative in selection.excluded):
            continue
        if direct_build and (not file.is_source or file.path != relative or file.is_directory):
            fail("sandbox_inputs requires regular source files at their workspace paths")
        if relative.startswith("/") or any([part in ["", ".", ".."] for part in relative.split("/")]):
            fail("Graph source requires a safe workspace-relative destination: " + relative)
        if relative in compile_only:
            # Keep Exists() and Compile globs stable without keying the action on source bytes.
            args.add_all(["", relative])
            continue
        stage(file, relative)
        if file.extension == "cs":
            coverage_sources[relative] = file.path
    for target, relative in ctx.attr.input_paths.items():
        files = target[DefaultInfo].files.to_list()
        if len(files) != 1:
            fail("Graph input_paths requires one file or directory per label")
        if not _safe_relative_path(relative):
            fail("Graph input_paths requires safe workspace-relative paths")
        stage(files[0], relative)
        if files[0].extension == "cs":
            coverage_sources[relative] = files[0].path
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

    # The portable Restore tree already carries the consumed package layout.
    lock = ctx.attr.package_lock[MSBuildPackageLockInfo] if ctx.attr.package_lock and (not cached or prepare) else None
    packages = depset(ctx.files.packages, transitive = [lock.archives] if lock else []).to_list()
    for file in packages:
        stage(file, ".package-source/" + file.basename)

    # Only synchronized plain shared-restore graphs have a known C# closure.
    sdk_inputs = (tc.restore if prepare else tc.managed) if shared else tc.sdk
    action_inputs = depset(sources + [contract, runner[0]] + ([ctx.file._linux_stable_paths] if linux_stable_paths else []), transitive = [sdk_inputs, restore_inputs] + ([lock.validations] if lock else []))
    if artifacts:
        action_inputs = depset([artifacts.plan], transitive = [action_inputs])

    # Bazel owns caching and keys all declared action inputs.
    action_env = {}

    # Schedule independent partitions in Bazel instead of nesting another
    # four-node scheduler in every local partition action.
    restricted = single_node(ctx) or bool(ctx.attr.partition_contracts and portable_partition)
    resources = single_node_resources if restricted else graph_resources
    if restricted:
        action_env[SINGLE_NODE_ENV] = "1"
    if ctx.attr.debug_source_root:
        action_env["RULES_MSBUILD_GRAPH_DEBUG_SOURCE_ROOT"] = ctx.attr.debug_source_root
    unused = artifacts.unused if artifacts else None
    if unused:
        outputs = outputs + [unused]
    if direct_build:
        if not selection or not matching_sdk or not artifacts or ctx.attr.source_root or ctx.attr.debug_source_root or ctx.attr.target != "Build":
            fail("sandbox_inputs requires an ordinary local partitioned Build with split outputs and the matching SDK")
        if cached and not getattr(prepared, "scope", None):
            fail("sandbox_inputs with cache_restore requires synchronized per-project Restore outputs")
        if shared or cached:
            action_env["RULES_MSBUILD_PARTITION_ASSETS"] = restore_root

        # A direct action has no shell environment. Let Bazel key an
        # explicit .NET CPU budget without importing other host settings.
        processors = ctx.configuration.default_shell_env.get("DOTNET_PROCESSOR_COUNT")
        if processors:
            action_env["DOTNET_PROCESSOR_COUNT"] = processors
        direct = ctx.actions.args()
        direct.add_all(["exec", runner[0].path + "/GraphBuild.dll", "sandbox-action", tc.dotnet.dirname, contract.path, root, artifacts.plan.path])

        # The contract already names all source files. Only generated boundary
        # references have a different physical path in the execroot.
        for destination, artifact in selection.compiler_inputs.items():
            direct.add_all([artifact.path, destination])
        action_env.update({
            "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
            "DOTNET_SKIP_FIRST_TIME_EXPERIENCE": "1",
            "DOTNET_NOLOGO": "1",
            "DOTNET_CLI_USE_MSBUILD_SERVER": "false",
            "MSBUILDUSESERVER": "0",
            "MSBUILDDISABLENODEREUSE": "1",
        })
        if ctx.attr.profile_build:
            action_env["RULES_MSBUILD_GRAPH_PROFILE"] = "1"
        ctx.actions.run(
            executable = tc.dotnet,
            arguments = [direct],
            inputs = action_inputs,
            outputs = outputs,
            unused_inputs_list = unused,
            env = action_env,
            resource_set = resources,
            execution_requirements = {"no-remote-exec": "1"},
            mnemonic = "MSBuildGraph",
        )
    else:
        if scope and cached:
            action_env["RULES_MSBUILD_SCOPED_RESTORE"] = "1"

            # NuGet can skip XML documentation before it reaches the package tree.
            if ctx.configuration.default_shell_env.get("NUGET_XMLDOC_MODE") == "skip":
                action_env["NUGET_XMLDOC_MODE"] = "skip"
        if shared or cached:
            action_env["RULES_MSBUILD_PARTITION_RESTORE"] = "create" if prepare else "apply"
        action_env["rules_msbuild_platform"] = "windows" if tc.is_windows else "posix"
        command = """set -eu
    dotnet="$PWD/$1"; runner="$PWD/$2"; output="$PWD/$3"; contract="$PWD/$4"; target="$5"; isolated="$6"; sandbox="$PWD/$7"; mode="$8"; prepared="$9"; profile="${10}"; retain="${11}"
    if test "$prepared" != -; then prepared="$PWD/$prepared"; fi
    plan="${12}"
    if test "$plan" != -; then plan="$PWD/$plan"; fi
    shift 12
    scratch=$(mktemp -d)
    staging=""
    trap 'rm -rf "$scratch"; if test -n "$staging"; then rm -rf "$staging"; fi' EXIT
    if test "$mode" = action && test "$target" != DesignTimeBuild; then
        # Keep private staging on the output volume for same-volume publication.
        mkdir -p "$output"
        staging=$(mktemp -d "$output/.stage.XXXXXXXX")
    fi
    if test "${RULES_MSBUILD_PARTITION_RESTORE:-}" = create; then staging="$scratch/restore"; fi
    build_root="${staging:-$output}"
    workspace="$build_root/workspace"
    mkdir -p "$workspace"
    while test "$#" -gt 0; do
        source="$PWD/$1"; relative="$2"; shift 2
        test ! -e "$workspace/$relative"
        # Most adjacent sources share a parent. Avoid forking dirname and
        # mkdir for each individual file.
        case "$relative" in
            */*) parent="$workspace/${relative%/*}"; test -d "$parent" || mkdir -p "$parent" ;;
        esac
        if test "$source" = "$PWD/"; then
            : > "$workspace/$relative"
        elif test -d "$source"; then
            mkdir -p "$workspace/$relative"
            cp -pRL "$source/." "$workspace/$relative/"
        else
            cp -pL "$source" "$workspace/$relative"
        fi
    done
    export DOTNET_ROOT="$(dirname "$dotnet")" DOTNET_CLI_HOME="$scratch" HOME="$scratch"
    if test "${RULES_MSBUILD_GRAPH_SINGLE_NODE:-}" = 1; then export TMPDIR="$scratch"; fi
    export PATH="$DOTNET_ROOT:/usr/bin:/bin"
    export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 DOTNET_NOLOGO=1
    export DOTNET_CLI_USE_MSBUILD_SERVER=false MSBUILDUSESERVER=0
    export MSBUILDDISABLENODEREUSE=1
    native_path() {
        if test "$1" = -; then echo -; return; fi
        case "$rules_msbuild_platform" in
            windows) cygpath -am "$1" ;;
            *) printf '%s\\n' "$1" ;;
        esac
    }
    case "$rules_msbuild_platform" in
        windows)
            export MSYS2_ARG_CONV_EXCL='*'
            native_scratch="$(native_path "$scratch")"
            mkdir -p "$scratch/appdata" "$scratch/localappdata" "$scratch/programfiles"
            export DOTNET_ROOT="$(native_path "$(dirname "$dotnet")")"
            export DOTNET_CLI_HOME="$native_scratch" HOME="$native_scratch"
            export USERPROFILE="$native_scratch" APPDATA="$native_scratch/appdata" LOCALAPPDATA="$native_scratch/localappdata"
            export TEMP="$native_scratch" TMP="$native_scratch" SystemTemp="$native_scratch"
            export NUGET_PACKAGES="$native_scratch/packages"
            # NuGet constructs machine-wide settings even with an explicit config.
            export PROGRAMFILES="$native_scratch/programfiles"
            export DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false DOTNET_GENERATE_ASPNET_CERTIFICATE=false
            export DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=true
            ;;
    esac
    if test "$isolated" = 1; then
        bash "$sandbox" "$(dirname "$dotnet")" "$runner" "$build_root" "$contract" "$scratch" "$target" "$mode" "$prepared" "$profile"
        if test "$mode" = prepare; then rm -rf "$workspace"; rm -f "$build_root/report.json"; fi
    else
        if test "$profile" = 1; then export RULES_MSBUILD_GRAPH_PROFILE=1; fi
        if test "${RULES_MSBUILD_PARTITION_RESTORE:-}" = create; then
            "$dotnet" exec "$runner/GraphBuild.dll" partition-restore "$workspace" "$contract" "$scratch/report.json" "$output"
            exit 0
        elif test "${RULES_MSBUILD_PARTITION_RESTORE:-}" = apply; then
            export RULES_MSBUILD_PARTITION_ASSETS="$prepared"
        fi
        # Ordinary builds publish in-process after MSBuild releases the workspace.
        set --
        if test -n "$staging"; then set -- --publish "$(native_path "$output")" "$retain" "$(native_path "$plan")"; fi
        "$dotnet" exec "$(native_path "$runner/GraphBuild.dll")" action "$(native_path "$workspace")" "$(native_path "$contract")" "$(native_path "$build_root/report.json")" "$target" "$@"
        exit 0
    fi
    # Isolated builds publish only after leaving the inner sandbox.
    if test -n "$staging"; then
        "$dotnet" exec "$(native_path "$runner/GraphBuild.dll")" publish "$(native_path "$contract")" "$(native_path "$staging")" "$(native_path "$output")" "$target" "$retain" "$(native_path "$plan")"
    fi
    """
        action = dict(
            resource_set = resources if linux_stable_paths or ctx.attr.partition_contracts or shared or cached else None,
            inputs = action_inputs,
            tools = [tc.dotnet],
            outputs = outputs,
            arguments = [args],
            env = action_env,
            mnemonic = "MSBuildGraphRestore" if prepare else "MSBuildGraph",
        )
        native_launcher = build_launcher(ctx)
        if native_launcher or linux_stable_paths:
            args.set_param_file_format("multiline")
            args.use_param_file("@%s", use_always = True)
        if linux_stable_paths:
            # External runtime graphs exceed Linux ARG_MAX. Expand in Bash
            # before staging so only individual file paths reach execve.
            command = """set -eu
    mapfile -t params < "${1#@}"
    set -- "${params[@]}"
    unset params
""" + command
        if native_launcher and not linux_stable_paths:
            action["arguments"] = ["graph", args]
            if unused:
                action["unused_inputs_list"] = unused
            ctx.actions.run(executable = native_launcher, **action)
        elif unused:
            launcher = ctx.actions.declare_file(ctx.label.name + ".build.sh")
            ctx.actions.write(launcher, "#!/bin/bash\n" + command, is_executable = True)
            ctx.actions.run(executable = launcher, unused_inputs_list = unused, **action)
        else:
            ctx.actions.run_shell(command = command, **action)
    if prepare:
        return [DefaultInfo(files = depset(outputs)), OutputGroupInfo(runner = depset(runner)), MSBuildGraphRestoreInfo(directory = output, scope = scope, contract = ctx.file.contract, runner = runner[0], sdk = tc.sdk)]
    return [
        DefaultInfo(files = depset(artifacts.outputs if artifacts else (outputs if design_time else [output]))),
        OutputGroupInfo(runner = depset(runner), workspace = depset([output]), diagnostics = depset(diagnostics), intermediates = depset([intermediates] if intermediates else [])),
        MSBuildGraphInfo(target = ctx.attr.target, directory = output, boundary = project_boundary(ctx, selection, artifacts), artifacts = artifacts, intermediates = intermediates, contract = contract, dotnet = tc.dotnet, sdk = tc.sdk, projects = ctx.attr.publish_outputs if ctx.attr.target == "Publish" else (selection.outputs if selection else ctx.attr.project_outputs), coverage_sources = coverage_sources),
        coverage_common.instrumented_files_info(ctx, source_attributes = ["srcs", "input_paths"], extensions = ["cs"]),
    ]

def _graph(ctx):
    return _graph_action(ctx)

def _restore(ctx):
    return _graph_action(ctx, prepare = True)

_GRAPH_ATTRS = {
    "automatic_restore": attr.bool(),
    "cache_restore": attr.bool(),
    "project_packages": attr.string_list_dict(),
    "restore_compile_inputs": attr.string_list(),
    "share_restore": attr.bool(),
    "partition_assets": attr.label(providers = [MSBuildGraphRestoreInfo]),
    "restore": attr.label(providers = [MSBuildGraphRestoreInfo]),
    "contract": attr.label(allow_single_file = [".json"], mandatory = True),
    "runner": attr.label(mandatory = True, cfg = "exec"),
    "srcs": attr.label_list(allow_files = True, mandatory = True),
    "bindings": attr.label_list(providers = [MSBuildBindingInfo], cfg = "exec"),
    "input_paths": attr.label_keyed_string_dict(allow_files = True),
    "packages": attr.label_list(allow_files = [".nupkg"]),
    "package_lock": attr.label(providers = [MSBuildPackageLockInfo]),
    "source_root": attr.string(),
    "automatic_sandbox_inputs": attr.bool(),
    "sandbox_inputs": attr.bool(doc = "Direct source reads in a local Bazel sandbox for plain SDK or qualified locked partitions."),
    "debug_source_root": attr.string(doc = "Opt-in absolute local source directory recorded in Debug PDBs for local debugging/hot reload. This changes metadata only; compilation still reads declared staged inputs."),
    "entry_projects": attr.string_list(doc = "Build the closure of these synchronized C# projects."),
    "external_projects": attr.label_list(providers = [MSBuildGraphInfo], doc = "Prebuilt graph targets supplying project references."),
    "project_inputs": attr.string_list_dict(),
    "restore_partition": attr.string(),
    "partition_contracts": attr.label(providers = [PartitionContractsInfo]),
    "project_roots": attr.label_list(providers = [ProjectReferencesInfo]),
    "project_definitions": attr.string_list(),
    "resolve_external_dependencies": attr.bool(),
    "reference_inputs": attr.bool(),
    "project_outputs": attr.string_list_dict(),
    "runfiles_extras": attr.string_list_dict(),
    "runtime_copies": attr.string_list_dict(doc = "Possible copy-local products per configured runtime directory."),
    "project_artifacts": attr.string_list_dict(doc = "Reference and symbol paths per configured project, empty when absent."),
    "split_outputs": attr.bool(doc = "Publish Build assemblies separately and compose the full workspace on request."),
    "publish_outputs": attr.string_list_dict(),
    "retain_intermediates": attr.bool(doc = "Expose SDK intermediates in the intermediates output group."),
    "profile_build": attr.bool(default = False, doc = "Opt-in runner operation timings; profiling is disabled by default."),
    "automatic_stable_paths": attr.bool(default = True),
    "optional_restore": attr.bool(default = False),
    "linux_stable_paths": attr.bool(default = False, doc = "Use bubblewrap on Linux for stable graph paths."),
    "_linux_stable_paths": attr.label(default = "//msbuild:graph-sandbox.sh", allow_single_file = True),
    "target": attr.string(default = "Build", values = ["Build", "Pack", "Publish", "DesignTimeBuild"]),
}

_msbuild_graph = rule(
    implementation = _graph,
    attrs = _GRAPH_ATTRS,
    toolchains = [NATIVE_TOOLS, "//msbuild:toolchain_type"] + EXECUTION_TOOLCHAINS,
)

_msbuild_graph_restore = rule(
    implementation = _restore,
    attrs = _GRAPH_ATTRS,
    toolchains = [NATIVE_TOOLS, "//msbuild:toolchain_type"] + EXECUTION_TOOLCHAINS,
)

def _partitioned_graph_impl(ctx):
    parts = ctx.attr.parts
    graphs = [part[MSBuildGraphInfo] for part in parts]
    projects = {}
    coverage_sources = {}
    for graph in graphs:
        if graph.boundary.contract != ctx.file.contract or graph.dotnet != graphs[0].dotnet:
            fail("Partitions must share a synchronized contract and SDK")
        projects.update(graph.projects)
        coverage_sources.update(graph.coverage_sources)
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
            target = "Build",
            directory = workspace,
            boundary = None,
            artifacts = artifacts,
            intermediates = None,
            contract = ctx.file.contract,
            dotnet = graphs[0].dotnet,
            sdk = graphs[0].sdk,
            projects = projects,
            coverage_sources = coverage_sources,
        ),
        coverage_common.instrumented_files_info(ctx, dependency_attributes = ["parts"]),
    ]

_partitioned_graph = rule(
    implementation = _partitioned_graph_impl,
    attrs = {
        "parts": attr.label_list(providers = [MSBuildGraphInfo], allow_empty = False),
        "contract": attr.label(allow_single_file = True, mandatory = True),
        "project_outputs": attr.string_list_dict(mandatory = True),
    },
    toolchains = [NATIVE_TOOLS, _TOOLCHAIN],
)

def msbuild_graph(name, linux_stable_paths = None, partitions = None, automatic_partitions = None, **kwargs):
    """Build one graph or a set of named partitions sharing one runner.

    Args:
      name: Graph target exposed to consumers.
      linux_stable_paths: Override the toolchain's stable path selection.
      partitions: Explicit project groups, "auto" for the synchronized plan, or None.
      automatic_partitions: Optional ownership dictionary supplied by ProjectSync.
      **kwargs: Graph configuration and inputs supplied by ProjectSync.
    """
    kwargs.update(
        linux_stable_paths = linux_stable_paths if linux_stable_paths != None else False,
        automatic_stable_paths = linux_stable_paths == None,
    )
    if partitions == "auto":
        if kwargs.get("entry_projects") or kwargs.get("external_projects"):
            fail("partitions cannot be combined with entry_projects or external_projects")
        partitions = None
        if (kwargs.get("target", "Build") == "Build" and kwargs.get("project_references") and
            not kwargs.get("restore") and not kwargs.get("retain_intermediates")):
            # A small graph may stay whole. Keep artifact-aware consumers
            # working when a later sync moves across that threshold.
            kwargs["split_outputs"] = True
            partitions = automatic_partitions
    targets = partition_targets(name, partitions, kwargs) if partitions != None else None
    references = kwargs.pop("project_references", {})
    entries = kwargs.get("entry_projects", [])
    labels = declare_project_references(name, references) if targets or entries else {}
    project_packages = kwargs.pop("project_packages", {})
    if kwargs.get("cache_restore"):
        if entries or kwargs.get("external_projects"):
            fail("cache_restore requires whole-graph Build or a partition plan")
        _msbuild_graph_restore(name = name + "_restore", project_packages = project_packages if targets else {}, **kwargs)
        kwargs["partition_assets"] = ":" + name + "_restore"
    if targets == None:
        if entries:
            kwargs["project_roots"] = [labels[path] for path in entries if path in labels]
        _msbuild_graph(name = name, **kwargs)
        return

    # Disconnected groups have no common Restore work. Reuse each group's
    # selected contract and let Bazel cache its NuGet walk independently.
    independent = kwargs.get("share_restore") and len(targets) > 1 and not any([
        part["external_projects"]
        for part in targets.values()
    ])
    if kwargs.get("share_restore") and not independent:
        _msbuild_graph_restore(name = name + "_partition_restore", **kwargs)
        kwargs["partition_assets"] = ":" + name + "_partition_restore"

    # Project the authoritative contract once. Each Build keys only its own file.
    partition_contracts(
        name = name + "__contracts",
        owners = {name + "__" + group: projects for group, projects in partitions.items()},
        entries = {target: part["entry_projects"] for target, part in targets.items()},
        project_roots = [labels[path] for part in targets.values() for path in part["entry_projects"]],
        tags = ["manual"],
        visibility = ["//visibility:private"],
        **{key: kwargs[key] for key in ["contract", "runner", "project_outputs", "project_artifacts", "reference_inputs", "resolve_external_dependencies", "testonly", "target_compatible_with", "exec_compatible_with"] if key in kwargs}
    )
    kwargs["partition_contracts"] = ":" + name + "__contracts"
    for target, selection in targets.items():
        roots = [labels[path] for path in selection["entry_projects"]]
        attrs = kwargs | selection
        if independent:
            _msbuild_graph_restore(name = target + "__restore", restore_partition = target, project_roots = roots, **attrs)
            attrs["partition_assets"] = ":" + target + "__restore"
        _msbuild_graph(name = target, project_roots = roots, **attrs)
    _partitioned_graph(
        name = name,
        parts = [":" + target for target in targets],
        contract = kwargs["contract"],
        project_outputs = kwargs["project_outputs"],
        **{key: kwargs[key] for key in ["tags", "visibility", "testonly", "target_compatible_with", "exec_compatible_with"] if key in kwargs}
    )

def msbuild_graph_restore(name, linux_stable_paths = None, **kwargs):
    """Prepare Restore; generated optional Restore falls back on portable platforms."""

    # Handwritten Restore and Build calls may share a synchronized attribute dict.
    kwargs.pop("project_references", None)
    _msbuild_graph_restore(name = name, linux_stable_paths = linux_stable_paths if linux_stable_paths != None else False, automatic_stable_paths = linux_stable_paths == None, **kwargs)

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
        if not _safe_relative_path(name) or "/" in name or name in files:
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
        if not _safe_relative_path(row.destination) or row.destination in files:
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
        if not _safe_relative_path(path):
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
    output = _copy_project_output(ctx, graph, directory, assembly, ".runtime", "MSBuildGraphRuntime")
    if not test or ctx.attr.test_protocol == "executable":
        return _create_executable_launcher(ctx, assembly.removesuffix(".dll") + ".dll", output, data, test)
    return _create_test_protocol_launcher(ctx, ctx.toolchains[_TOOLCHAIN], assembly.removesuffix(".dll"), output, data, graph.coverage_sources)

def _test(ctx):
    _validate_test(ctx)
    if ctx.coverage_instrumented() and ctx.attr.test_protocol == "executable":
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
    toolchains = [NATIVE_TOOLS, _TOOLCHAIN, config_common.toolchain_type(_RUNTIME_TOOLCHAIN, mandatory = False), config_common.toolchain_type(_SHELL_TOOLCHAIN, mandatory = False)],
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
        if not _safe_relative_path(path):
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
            if not _safe_relative_path(path):
                fail("Graph layout requires safe workspace-relative outputs")
        if destination != "." and not _safe_relative_path(destination):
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
    toolchains = [NATIVE_TOOLS, _TOOLCHAIN],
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
    toolchains = [NATIVE_TOOLS, _TOOLCHAIN],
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
    if not _safe_relative_path(path):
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
    toolchains = [NATIVE_TOOLS, _TOOLCHAIN],
)
