"""Project synchronization for build actions and explicit workspace updates."""

load("//msbuild:groups.bzl", "ProjectGroupInfo")
load("//msbuild/private:defaults.bzl", "DOTNET_ISOLATED_ENV", "EXECUTION_TOOLCHAINS", "SingleNodeSettingInfo", "SyncProfileSettingInfo", "shell_env_exports")
load("//msbuild/private:macro.bzl", "require_static")
load("//msbuild/private:native_tools.bzl", "ARTIFACT_TOOLCHAINS", "NATIVE_TOOLS", "build_launcher", "require_target_sdk", "target_native_tools", "unified_native_tools", "windows_launcher", "windows_tools")
load("//msbuild/private:paths.bzl", "safe_relative_path", _RUNTIME_TOOLCHAIN = "RUNTIME_TOOLCHAIN", _TOOLCHAIN = "TOOLCHAIN", _quote = "quote", _runfile = "runfile")
load("//msbuild/private:providers.bzl", "MSBuildBindingInfo", "MSBuildPackageLockInfo")
load("//msbuild/private:sdk_bootstrap.bzl", "bootstrap_project")
load("//msbuild/private:shell_launcher.bzl", _SHELL_LAUNCHER_TOOLCHAINS = "SHELL_LAUNCHER_TOOLCHAINS", _bash_dotnet_host_prelude = "bash_dotnet_host_prelude", _resolve_host_inputs = "resolve_host_inputs", _shell_default_info = "shell_default_info", _shell_launcher_attrs = "shell_launcher_attrs", _write_shell_script = "write_shell_script")
load("//msbuild/private:sync_preparation.bzl", "prepare_sync", "sync_launcher")

def _source_globs_impl(ctx):
    if ctx.attr.package_crossings:
        fail("Compile glob crosses a Bazel package; rerun sync: %s" % ctx.attr.package_crossings)
    actual = sorted([file.owner.package + "/" + file.owner.name if file.owner.package else file.owner.name for file in ctx.files.srcs])
    if actual != sorted(ctx.attr.expected) or any([not file.is_source for file in ctx.files.srcs]):
        expected = {path: True for path in ctx.attr.expected}
        found = {path: True for path in actual}
        fail("Source glob membership changed; rerun sync (bazel run //:sync). Globs require source files. Missing: %s; added: %s" % (
            sorted([path for path in expected if path not in found])[:10],
            sorted([path for path in found if path not in expected])[:10],
        ))
    if any([not file.is_source for file in ctx.files.compile_srcs]):
        fail("Compile globs require authored source files")
    return [DefaultInfo(files = depset(ctx.files.srcs + ctx.files.compile_srcs))]

_source_globs = rule(
    implementation = _source_globs_impl,
    attrs = {
        "srcs": attr.label_list(allow_files = [".cs"]),
        "compile_srcs": attr.label_list(allow_files = [".cs"]),
        "package_crossings": attr.string_list(),
        "expected": attr.string_list(),
    },
)

def sync_source_globs(name, globs, compile_globs = []):
    """Check generated source globs during analysis, keeping sync runnable.

    Args:
        name: Generated source target name.
        globs: Flat patterns mapped to the filenames recorded by ProjectSync.
        compile_globs: Reviewed Compile-only patterns with dynamic membership.
    """
    if native.package_name():
        fail("Generated source globs belong in the workspace root")
    sources = []
    expected = []
    for pattern, names in globs.items():
        directory = pattern.rsplit("/", 1)[0]
        sources.extend(native.glob([pattern], allow_empty = True))
        expected.extend([directory + "/" + filename for filename in names])
    package_patterns = {}
    directories = {}
    for pattern in compile_globs:
        recursive = pattern.endswith("**/*.cs")
        parts = pattern.split("/")[:(-2 if recursive else -1)]
        directory = "/".join(parts)
        directories[pattern] = directory
        for depth in range(1, len(parts) + 1):
            package_patterns["/".join(parts[:depth])] = True
        if recursive:
            package_patterns[(directory + "/" if directory else "") + "**"] = True
    exclusions = ["**/bin/**", "**/obj/**", "**/bazel-*/**", "**/.*", "**/.*/**"]
    source_exclusions = ["**/bin/**/*.cs", "**/obj/**/*.cs", "**/bazel-*/**/*.cs", "**/.*/**/*.cs", "**/.*"]
    packages = native.subpackages(include = package_patterns.keys(), exclude = exclusions, allow_empty = True) if package_patterns else []
    crossings = [pattern for pattern in compile_globs if any([
        directories[pattern] == package or directories[pattern].startswith(package + "/") or
        (pattern.endswith("**/*.cs") and (not directories[pattern] or package.startswith(directories[pattern] + "/")))
        for package in packages
    ])]
    _source_globs(
        name = name,
        srcs = sources,
        expected = expected,
        compile_srcs = native.glob(compile_globs, exclude = source_exclusions, allow_empty = True) if compile_globs else [],
        package_crossings = crossings,
    )

def _sync_runner_impl(ctx):
    tc = ctx.toolchains[_TOOLCHAIN]
    payload = ctx.actions.declare_directory(ctx.label.name + ".project-sync")
    bootstrap_project(
        ctx,
        tc.dotnet,
        ctx.file._project,
        ctx.attr._sources[DefaultInfo].files,
        [payload],
        "MSBuildSyncBootstrap",
        path_map = True,
        launcher = build_launcher(ctx),
        sdk_toolchain = _TOOLCHAIN,
        sdk_files = tc.managed,
        reuse_sdk_assemblies = tc.reuse_sdk_assemblies and ctx.attr.allow_reuse_sdk_assemblies,
    )
    return [DefaultInfo(files = depset([payload]))]

msbuild_sync_runner = rule(
    implementation = _sync_runner_impl,
    toolchains = [NATIVE_TOOLS, _TOOLCHAIN],
    attrs = {
        "allow_reuse_sdk_assemblies": attr.bool(default = True),
        "_sources": attr.label(default = Label("//tools/ProjectSync:sources")),
        "_project": attr.label(default = Label("//tools/ProjectSync:ProjectSync.csproj"), allow_single_file = True),
    },
)

def _sync_impl(ctx):
    if ctx.label.package:
        fail("msbuild_sync currently belongs in the workspace root BUILD file")
    if ctx.attr.nuget_update and ctx.attr.srcs:
        fail("NuGet updates resolve packages explicitly; srcs caching is only for msbuild_sync")
    tc = ctx.toolchains[_TOOLCHAIN]
    payload = ctx.file._nuget_runner if (ctx.attr.nuget_update and tc.reuse_sdk_assemblies) else ctx.file._runner
    if ctx.attr.nuget_update or ctx.attr.command:
        return sync_launcher(ctx, tc, payload)
    if any([target in ctx.attr.inputs for target in ctx.attr.build_inputs]):
        fail("A producer cannot be both inputs and build_inputs")
    bound = []
    input_files = []
    producer_trees = {}
    for target, path in (ctx.attr.inputs | ctx.attr.build_inputs).items():
        files = target[DefaultInfo].files.to_list()
        if len(files) != 1:
            fail("sync inputs require exactly one file or directory tree per label")
        bound.append({"path": path, "label": str(target.label), "runfile": _runfile(ctx, files[0]), "directory": files[0].is_directory, "buildOnly": target in ctx.attr.build_inputs})
        input_files.extend(files)
        if files[0].is_directory:
            producer_trees[files[0]] = True
    locks = {str(target.label): target for target in ctx.attr.package_locks + ([ctx.attr.package_lock] if ctx.attr.package_lock else [])}

    # Disposable Restore already expands these archives in a private package root.
    inventory = ctx.attr.package_lock[MSBuildPackageLockInfo] if ctx.attr.package_build and ctx.attr.package_lock and not ctx.attr.package_locks else None
    archives = getattr(inventory, "archive_by_directory", None)
    validations = inventory.validations if archives else depset()
    if archives:
        package_files = inventory.archives
    else:
        package_files = depset(transitive = [target[MSBuildPackageLockInfo].files for target in locks.values()])
    identities = {}
    package_locks = []
    default_lock_label = (ctx.attr.package_lock_name or str(ctx.attr.package_lock.label)) if ctx.attr.package_lock else None
    for label, target in locks.items():
        if ctx.attr.package_lock and target.label == ctx.attr.package_lock.label:
            label = default_lock_label
        members = []
        for row in target[MSBuildPackageLockInfo].rows:
            identity = row["id"].lower() + "/" + row["version"].lower()
            if identity in identities and identities[identity] != row:
                fail("Conflicting sync package source: " + identity)
            identities[identity] = row
            members.append(identity)
        package_locks.append({"label": label, "packages": members})
    packages = [{"id": row["id"], "version": row["version"], "runfile": _runfile(ctx, row["archive"] if archives else row["file"]), "archive": bool(archives)} for row in identities.values()]
    evaluation_bindings = []
    binding_files = []
    for target in ctx.attr.bindings:
        binding = target[MSBuildBindingInfo]
        tool = binding.tool
        closure = binding.tool.directory
        evaluation_bindings.append({"label": str(target.label), "property": binding.property_name, "runfiles": [_runfile(ctx, closure)], "entry": tool.entry_point, "closure": True})
        binding_files.append(closure)
    manifest = ctx.actions.declare_file(ctx.label.name + ".sync-inputs.json")
    ctx.actions.write(manifest, json.encode({"inputs": bound, "packages": packages, "packageLock": default_lock_label, "bindings": evaluation_bindings, "packageLocks": package_locks}))
    files = depset(input_files + binding_files, transitive = [package_files]) if input_files or binding_files or identities else None
    if ctx.attr.srcs or ctx.attr.group:
        return prepare_sync(ctx, tc, payload, manifest, files, validations, producer_trees)
    return sync_launcher(ctx, tc, payload, manifest = manifest, files = files, validations = validations)

_SYNC_ATTRS = {
    "projects": attr.string_list(mandatory = True),
    "group": attr.label(providers = [ProjectGroupInfo]),
    "srcs": attr.label_list(allow_files = True),
    "output": attr.string(default = "nuget.lock.json"),
    "nuget_update": attr.bool(),
    "command": attr.string(values = ["", "init", "update"]),
    "configuration": attr.string(default = "Release"),
    "framework": attr.string(),
    "package_build": attr.bool(),
    "resolve_references": attr.bool(),
    "infer_references": attr.bool(),
    "compile_membership": attr.bool(),
    "package_inputs": attr.string_list(),
    "bindings": attr.label_list(providers = [MSBuildBindingInfo], cfg = "exec"),
    "inputs": attr.label_keyed_string_dict(allow_files = True),
    "build_inputs": attr.label_keyed_string_dict(allow_files = True),
    "package_lock": attr.label(providers = [MSBuildPackageLockInfo]),
    "package_lock_name": attr.string(),
    "package_locks": attr.label_list(providers = [MSBuildPackageLockInfo]),
    "mappings": attr.label(allow_single_file = [".json"]),
    "_runner": attr.label(default = Label("//tools/ProjectSync:runner"), cfg = "exec", allow_single_file = True),
    "_nuget_runner": attr.label(default = Label("//tools/ProjectSync:nuget_runner"), cfg = "exec", allow_single_file = True),
    "_single_node_setting": attr.label(default = Label("//msbuild:single_node"), providers = [SingleNodeSettingInfo]),
    "_sync_profile_setting": attr.label(default = Label("//msbuild:sync_profile"), providers = [SyncProfileSettingInfo]),
}

_sync = rule(
    implementation = _sync_impl,
    executable = True,
    toolchains = [NATIVE_TOOLS, _TOOLCHAIN] + _SHELL_LAUNCHER_TOOLCHAINS + EXECUTION_TOOLCHAINS,
    attrs = _SYNC_ATTRS | _shell_launcher_attrs(),
)

_contract = rule(
    implementation = _sync_impl,
    toolchains = [_TOOLCHAIN] + EXECUTION_TOOLCHAINS,
    attrs = _SYNC_ATTRS | {"_contract_only": attr.bool(default = True)},
)

def msbuild_init(name, **kwargs):
    """Expose ProjectSync's create-only workspace initializer."""
    _sync(name = name, projects = [], command = "init", **kwargs)

def msbuild_sync(name, projects = None, mappings = None, inputs = {}, package_lock = None, bindings = [], package_locks = [], configuration = "Release", framework = "", package_build = None, package_inputs = [], resolve_references = None, build_inputs = {}, srcs = None, qualification_cache = None, seed_build_cache = None, *, infer_references = False, contract_only = False, group = None, compile_membership = False, **kwargs):
    """Declare a tool that evaluates local projects and writes graph.generated.json and graph.generated.bzl.

    Args:
        name: Target name, conventionally sync for a publisher or contract for a build input.
        contract_only: Return a single JSON artifact for msbuild_graph instead of a runnable publisher. Requires srcs or group.
        projects: Workspace-relative project paths or a single .sln/.slnx. Omit with group.
        group: Root msbuild_project_group supplying the default contract. Reachable group contracts are available through msbuild_group_contract or the group_contracts output group. Requires contract_only.
        srcs: Optional complete authored workspace snapshot. Bazel caches preparation; use inputs for generated producers. Exclude generated declarations and build outputs.
        configuration: Graph configuration, default Release.
        framework: Optional graph target framework; empty builds declared frameworks.
        package_build: Offline Restore/package evaluation. Defaults on with closed package inventories or complete srcs; False disables it.
        seed_build_cache: Retired; rejected. Bazel caches declared actions.
        qualification_cache: Retired; rejected. Bazel caches declared preparation.
        infer_references: Use evaluated SDK project outputs and resolved package assets for reviewed locked C# graphs.
        compile_membership: Key Sync on C# source paths for plain package-free SDK projects. Requires contract_only and package_build = False. Build still reads source contents.
        resolve_references: Defaults on with package_build. Captures supported SDK-selected compiler/copy bindings; unsupported boundaries stay conservative.
        package_inputs: Additional workspace-relative files read by reviewed package tasks.
        mappings: Optional JSON file with reviewed input, output and dependency contracts.
        inputs: Single-file or directory-tree labels mapped to workspace-relative evaluation/build paths.
        build_inputs: Same bindings, with content used only by Build. Restore sees empty files with the declared layout; requires preparedRestore and reviewed Restore logic that does not read their contents.
        bindings: Complete tool layouts bound to task properties during evaluation.
        package_lock: Optional default closed NuGet package set, including imported SDKs.
        package_locks: Additional package inventories available to evaluation.
        **kwargs: Common Bazel attributes such as visibility and tags.
    """
    require_static(
        projects = projects,
        group = group,
        srcs = srcs,
        contract_only = contract_only,
        compile_membership = compile_membership,
        infer_references = infer_references,
        package_build = package_build,
        package_lock = package_lock,
        resolve_references = resolve_references,
    )
    if package_build == None or compile_membership:
        require_static(package_locks = package_locks)
    if compile_membership:
        require_static(inputs = inputs, build_inputs = build_inputs, mappings = mappings, bindings = bindings)
    if compile_membership or infer_references:
        require_static(package_inputs = package_inputs)
    if qualification_cache != None or seed_build_cache != None:
        fail("Project qualification and Build seeding caches were retired; use Bazel action caching")
    if group and (not contract_only or projects != None or srcs != None):
        fail("group requires contract_only and supplies projects and srcs")
    if contract_only and not (srcs or group):
        fail("contract_only requires a complete srcs workspace snapshot or a project group")
    if srcs != None and not srcs:
        fail("Cached sync requires a nonempty srcs workspace snapshot")
    if not (projects or group):
        fail("msbuild_sync requires at least one entry project or a project group")
    projects = projects or []
    if package_build == None:
        package_build = bool(package_lock or package_locks or srcs or group)
    if resolve_references == None:
        resolve_references = package_build
    if compile_membership and (not contract_only or package_build or resolve_references or infer_references or
                               package_lock or package_locks or package_inputs or inputs or build_inputs or bindings or mappings or
                               any([not project.endswith(".csproj") for project in projects])):
        fail("compile_membership requires a package-free contract_only target with package_build = False and no mappings or producers")
    if infer_references:
        if not ((srcs or group) and package_lock and package_build and resolve_references) or package_inputs:
            fail("infer_references requires declared sources and a locked graph without custom package inputs")
    if resolve_references and not package_build:
        fail("resolve_references requires package_build for private offline Restore and qualification Build")
    for project in projects:
        if not safe_relative_path(project) or not (project.endswith(".csproj") or project.endswith(".vbproj") or project.endswith(".fsproj") or project.endswith(".proj") or project.endswith(".ilproj") or project.endswith(".sln") or project.endswith(".slnx")):
            fail("Expected a workspace-relative .csproj, .vbproj, .fsproj, .proj, .ilproj, .sln or .slnx path: " + project)

    # Keep apparent external labels portable across Bazel canonical-name changes.
    lock_name = package_lock if type(package_lock) == "string" and package_lock.startswith("@") and not package_lock.startswith("@@") else ""
    target = _contract if contract_only else _sync
    target(name = name, projects = projects, srcs = srcs or [], group = group, package_lock_name = lock_name, configuration = configuration, framework = framework, package_build = package_build, package_inputs = package_inputs, resolve_references = resolve_references, infer_references = infer_references, compile_membership = compile_membership, mappings = mappings, inputs = inputs, build_inputs = build_inputs, package_lock = package_lock, package_locks = package_locks, bindings = bindings, **kwargs)

def msbuild_nuget_update(name, projects, output = "nuget.lock.json", configuration = "Release", framework = "", mappings = None, **kwargs):
    """Resolve with the declared SDK's NuGet; commit native locks and archive manifest.

    Args:
        name: Runnable update target.
        projects: Workspace-relative entry project paths.
        output: Workspace-relative archive manifest path.
        configuration: MSBuild configuration to resolve.
        framework: Build framework selection; Restore retains all authored frameworks.
        mappings: The same graph-wide and per-entry properties supplied to sync.
        **kwargs: Common Bazel attributes.
    """
    require_static(projects = projects)
    if not projects:
        fail("msbuild_nuget_update requires entry projects")
    _sync(name = name, projects = projects, output = output, configuration = configuration, framework = framework, mappings = mappings, nuget_update = True, **kwargs)

def _diagnostic_impl(ctx):
    command = ctx.attr.command
    target = ctx.attr.target
    if not target.startswith("//"):
        fail("Use a workspace target such as //:app")
    win_tools = windows_tools(ctx)
    tools = target_native_tools(ctx)
    if tools and unified_native_tools(ctx):
        if win_tools:
            request = ctx.actions.declare_file(ctx.label.name + ".launch.json")
            ctx.actions.write(request, json.encode({"command": command, "target": target}))
            return windows_launcher(ctx, win_tools, request, [], depset(), tool = "artifact_tools")
        launcher = ctx.actions.declare_file(ctx.label.name)
        _write_shell_script(ctx, launcher, """#!/usr/bin/env bash
set -euo pipefail
resolve_runfile %s
tool="$RULES_MSBUILD_RESOLVED_RUNFILE"
workspace="${BUILD_WORKSPACE_DIRECTORY:?Run with bazel run}"
case "$rules_msbuild_platform" in windows) workspace="$(native_path "$workspace")" ;; esac
exec "$tool" %s "$workspace" %s "$@"
""" % (_quote(_runfile(ctx, tools.artifact_tools)), _quote(command), _quote(target)))
        return [_shell_default_info(ctx, launcher, [tools.artifact_tools])]

    tc = ctx.toolchains[_TOOLCHAIN]
    require_target_sdk(ctx, tc, "Managed msbuild_" + command)
    if win_tools:
        request = ctx.actions.declare_file(ctx.label.name + ".launch.json")
        ctx.actions.write(request, json.encode({
            "mode": command,
            "dotnet": _runfile(ctx, tc.dotnet),
            "runner": _runfile(ctx, tc.runner),
            "version": tc.sdk_version,
            "arguments": [target],
            "singleNode": False,
            "mappings": None,
            "prepared": None,
            "inputs": None,
        }))
        return windows_launcher(ctx, win_tools, request, [tc.dotnet, tc.runner], depset(transitive = [tc.runtime, tc.runner_support]), tool = "launcher")

    runtime_tc = ctx.toolchains[_RUNTIME_TOOLCHAIN]
    if runtime_tc != None and runtime_tc.runtime.launch_mode == "dotnet":
        host = runtime_tc.runtime
        host_inputs = _resolve_host_inputs(host)
        entry_point = host.entry_point
    else:
        host_inputs = struct(direct = True, input = tc.dotnet, files = tc.runtime)
        entry_point = tc.dotnet.basename
    launcher = ctx.actions.declare_file(ctx.label.name)
    _write_shell_script(ctx, launcher, """#!/usr/bin/env bash
set -euo pipefail
%s
resolve_runfile %s
runner="$RULES_MSBUILD_NATIVE_RUNFILE"
workspace="${BUILD_WORKSPACE_DIRECTORY:?Run with bazel run}"
case "$rules_msbuild_platform" in windows) workspace="$(native_path "$workspace")" ;; esac
%s
exec "$dotnet" "$runner" %s "$workspace" %s "$@"
""" % (
        _bash_dotnet_host_prelude(ctx, host_inputs.input, host_inputs.direct, entry_point),
        _quote(_runfile(ctx, tc.runner)),
        shell_env_exports(DOTNET_ISOLATED_ENV),
        _quote(command),
        _quote(target),
    ))
    return [_shell_default_info(ctx, launcher, [host_inputs.input, tc.runner], transitive_files = depset(transitive = [host_inputs.files, tc.runner_support]))]

_diagnostic = rule(
    implementation = _diagnostic_impl,
    executable = True,
    toolchains = ARTIFACT_TOOLCHAINS + [config_common.toolchain_type(_RUNTIME_TOOLCHAIN, mandatory = False)] + _SHELL_LAUNCHER_TOOLCHAINS,
    attrs = {
        "command": attr.string(mandatory = True, values = ["explain", "profile"]),
        "target": attr.string(mandatory = True),
    } | _shell_launcher_attrs(),
)

def msbuild_explain(name, target, **kwargs):
    """Compare workspace inputs recorded by Bazel for a local build target."""
    _diagnostic(name = name, command = "explain", target = target, **kwargs)

def msbuild_profile(name, target, **kwargs):
    """Summarize recorded actions and timings for a local build target."""
    _diagnostic(name = name, command = "profile", target = target, **kwargs)

def msbuild_update(name, packages, **kwargs):
    """Refresh generated locks and graph in a disposable workspace.

    Args:
        name: Update target name.
        packages: Refresh package locks before the graph.
        **kwargs: Common Bazel attributes.
    """
    require_static(packages = packages)
    upgrade = "upgrade" if name == "update" else name + "_upgrade"
    for target, mode in [(name, "update"), (upgrade, "upgrade")]:
        _sync(name = target, projects = ["packages" if packages else "graph", mode], command = "update", **kwargs)
