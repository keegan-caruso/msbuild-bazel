"""Project synchronization for build actions and explicit workspace updates."""

load("//msbuild:groups.bzl", "ProjectGroupInfo")
load("//msbuild/private:artifact_tools.bzl", "LAUNCH_TOOLCHAINS", "managed_launcher_env", "target_sdk", "windows_launcher", "windows_target")
load("//msbuild/private:defaults.bzl", "DOTNET_ISOLATED_ENV", "EXECUTION_TOOLCHAINS", "SingleNodeSettingInfo", "shell_env_exports")
load("//msbuild/private:macro.bzl", "require_static")
load("//msbuild/private:paths.bzl", "safe_relative_path", _RUNTIME_TOOLCHAIN = "RUNTIME_TOOLCHAIN", _TOOLCHAIN = "TOOLCHAIN", _quote = "quote", _runfile = "runfile")
load("//msbuild/private:providers.bzl", "MSBuildBindingInfo", "MSBuildPackageInfo", "MSBuildPackageLockInfo")
load("//msbuild/private:sdk_bootstrap.bzl", "bootstrap_project")
load("//msbuild/private:shell_launcher.bzl", _bash_dotnet_host_prelude = "bash_dotnet_host_prelude", _resolve_host_inputs = "resolve_host_inputs", _shell_default_info = "shell_default_info", _shell_launcher_attrs = "shell_launcher_attrs", _write_shell_script = "write_shell_script")
load("//msbuild/private:sync_preparation.bzl", "QUALIFICATION_FLAGS", "grouped_contract_impl", "live_sync_impl", "nuget_update_impl", "prepared_contract_impl", "prepared_sync_impl", "workspace_command_impl")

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
        sdk_version = tc.sdk_version,
        sdk_files = tc.managed,
        reuse_sdk_assemblies = tc.reuse_sdk_assemblies and ctx.attr.allow_reuse_sdk_assemblies,
    )
    return [DefaultInfo(files = depset([payload]))]

msbuild_sync_runner = rule(
    implementation = _sync_runner_impl,
    toolchains = [_TOOLCHAIN],
    attrs = {
        "allow_reuse_sdk_assemblies": attr.bool(default = True),
        "_sources": attr.label(default = Label("//tools/ProjectSync:sources")),
        "_project": attr.label(default = Label("//tools/ProjectSync:ProjectSync.csproj"), allow_single_file = True),
    },
)

def _inspect_impl(ctx):
    tc = ctx.toolchains[_TOOLCHAIN]
    sdk = target_sdk(ctx, tc, "ProjectSync inspect")
    payload = ctx.file._runner
    packages = [target[MSBuildPackageInfo] for target in ctx.attr.sdk_packages]
    archives = depset(transitive = [package.archives for package in packages])
    files = depset(transitive = [sdk.sdk, archives] + [package.validations for package in packages])
    if windows_target(ctx):
        request = ctx.actions.declare_file(ctx.label.name + ".launch.json")
        ctx.actions.write(request, json.encode({
            "mode": "inspect",
            "dotnet": _runfile(ctx, sdk.dotnet),
            "runner": _runfile(ctx, payload) + "/ProjectSync.dll",
            "version": sdk.sdk_version,
            "arguments": [_runfile(ctx, archive) for archive in archives.to_list()],
            "portable": bool(managed_launcher_env(ctx, tc)),
        }))
        return windows_launcher(ctx, request, [sdk.dotnet, payload], files)
    setup = []
    for archive in archives.to_list():
        setup.append("resolve_runfile " + _quote(_runfile(ctx, archive)))
        setup.append('args+=(--sdk-archive "$RULES_MSBUILD_RESOLVED_RUNFILE")')
    launcher = ctx.actions.declare_file(ctx.label.name)
    _write_shell_script(ctx, launcher, """#!/usr/bin/env bash
set -euo pipefail
%s
resolve_runfile %s
runner="$RULES_MSBUILD_RESOLVED_RUNFILE"
workspace="${BUILD_WORKSPACE_DIRECTORY:-$PWD}"
if [[ $# -gt 0 && "$1" != -* ]]; then workspace="$1"; shift; fi
args=(inspect "$workspace" "$DOTNET_ROOT/sdk/"%s)
%s
%s
exec "$dotnet" "$runner" "${args[@]}" "$@"
""" % (
        _bash_dotnet_host_prelude(ctx, sdk.dotnet, True, sdk.dotnet.basename),
        _quote(_runfile(ctx, payload) + "/ProjectSync.dll"),
        _quote(sdk.sdk_version),
        "\n".join(setup),
        shell_env_exports(DOTNET_ISOLATED_ENV | managed_launcher_env(ctx, tc)),
    ))
    return [_shell_default_info(ctx, launcher, [sdk.dotnet, payload], transitive_files = files)]

msbuild_inspect = rule(
    implementation = _inspect_impl,
    doc = "Run ProjectSync inspect [workspace] --output FILE directly or as a generator subprocess.",
    executable = True,
    toolchains = LAUNCH_TOOLCHAINS,
    attrs = _shell_launcher_attrs() | {
        "sdk_packages": attr.label_list(providers = [MSBuildPackageInfo], doc = "Locked package SDKs to resolve offline, e.g. Microsoft.Build.Traversal."),
        "_runner": attr.label(default = Label("//tools/ProjectSync:runner"), cfg = "exec", allow_single_file = True),
    },
)

_RUNNER_ATTRS = {
    "_runner": attr.label(default = Label("//tools/ProjectSync:runner"), cfg = "exec", allow_single_file = True),
    "_single_node_setting": attr.label(default = Label("//msbuild:single_node"), providers = [SingleNodeSettingInfo]),
}

_EVALUATION_ATTRS = _RUNNER_ATTRS | {
    "configuration": attr.string(default = "Release"),
    "framework": attr.string(),
    "mappings": attr.label(allow_single_file = [".json"]),
}

_SYNC_ATTRS = _EVALUATION_ATTRS | {
    "qualification_mode": attr.string(mandatory = True, values = ["auto"] + QUALIFICATION_FLAGS.keys()),
    "package_inputs": attr.string_list(),
    "bindings": attr.label_list(providers = [MSBuildBindingInfo], cfg = "exec"),
    "inputs": attr.label_keyed_string_dict(allow_files = True),
    "build_inputs": attr.label_keyed_string_dict(allow_files = True),
    "default_package_lock": attr.string(),
    "package_locks": attr.label_list(providers = [MSBuildPackageLockInfo]),
}

_PROJECT_ATTRS = {"projects": attr.string_list(mandatory = True, allow_empty = False)}
_SNAPSHOT_ATTRS = _SYNC_ATTRS | _PROJECT_ATTRS | {"srcs": attr.label_list(allow_files = True, mandatory = True, allow_empty = False)}

def _runnable(implementation, attrs):
    return rule(
        implementation = implementation,
        executable = True,
        toolchains = LAUNCH_TOOLCHAINS + EXECUTION_TOOLCHAINS,
        attrs = attrs | _shell_launcher_attrs(),
    )

_workspace_command = _runnable(workspace_command_impl, _RUNNER_ATTRS | {
    "command": attr.string(mandatory = True, values = ["init", "update"]),
    "arguments": attr.string_list(),
})

_nuget_update = _runnable(nuget_update_impl, _EVALUATION_ATTRS | _PROJECT_ATTRS | {
    "output": attr.string(mandatory = True),
    "_nuget_runner": attr.label(default = Label("//tools/ProjectSync:nuget_runner"), cfg = "exec", allow_single_file = True),
})

_live_sync = _runnable(live_sync_impl, _SYNC_ATTRS | _PROJECT_ATTRS)
_prepared_sync = _runnable(prepared_sync_impl, _SNAPSHOT_ATTRS)

_prepared_contract = rule(
    implementation = prepared_contract_impl,
    toolchains = [_TOOLCHAIN] + EXECUTION_TOOLCHAINS,
    attrs = _SNAPSHOT_ATTRS,
)

_grouped_contract = rule(
    implementation = grouped_contract_impl,
    toolchains = [_TOOLCHAIN] + EXECUTION_TOOLCHAINS,
    attrs = _SYNC_ATTRS | {"groups": attr.label_list(providers = [ProjectGroupInfo], mandatory = True, allow_empty = False)},
)

def msbuild_init(name, **kwargs):
    """Expose ProjectSync's create-only workspace initializer."""
    _workspace_command(name = name, command = "init", **kwargs)

def msbuild_sync(name, projects = None, *, srcs = None, qualification_mode = "auto", **kwargs):
    """Publish graph.generated.json and graph.generated.bzl with bazel run.

    Args:
        name: Runnable target name, conventionally sync.
        projects: Workspace-relative project paths or a single .sln/.slnx.
        srcs: Optional complete authored workspace snapshot for cacheable preparation.
        qualification_mode: auto, full, restore, none, or inferred (requires srcs and package_lock).
        **kwargs: Optional mappings, inputs, build_inputs, bindings, package_lock,
            package_locks, package_inputs, configuration, framework and common Bazel attributes.
    """
    if "group" in kwargs or "groups" in kwargs:
        fail("group or groups supplies projects and srcs on msbuild_contract only")
    _declare_sync(name, projects, srcs, qualification_mode, publish = True, **kwargs)

def msbuild_contract(name, projects = None, *, srcs = None, group = None, groups = None, qualification_mode = "auto", full_sync = False, **kwargs):
    """Build a JSON contract for msbuild_graph without publishing workspace files.

    Args:
        name: Build target name, conventionally contract.
        projects: Workspace-relative project paths or a single .sln/.slnx. Omit with group or groups.
        srcs: Complete authored workspace snapshot. Exclude generated declarations and outputs.
        group: Root msbuild_project_group supplying projects and sources instead.
        groups: Nonempty list of root groups sharing one contract per reachable group.
        qualification_mode: auto, full, restore, none, membership or inferred.
        full_sync: Shorthand for qualification_mode = "full".
        **kwargs: Same optional bindings, configuration and Bazel attributes as msbuild_sync.
    """
    if type(full_sync) != "bool":
        fail("full_sync must be a boolean")
    if full_sync:
        if qualification_mode != "auto":
            fail("Specify only one of full_sync or qualification_mode")
        qualification_mode = "full"
    require_static(group = group, groups = groups)
    if group != None:
        if groups != None:
            fail("Specify only one of group or groups")
        groups = [group]
    if groups != None:
        if projects != None or srcs != None:
            fail("group or groups supplies projects and srcs on msbuild_contract only")
        if type(groups) not in ["list", "tuple"] or not groups:
            fail("groups must be a nonempty list of root project groups")
    _declare_sync(name, projects, srcs, qualification_mode, publish = False, groups = groups, **kwargs)

def _declare_sync(name, projects, srcs, qualification_mode, *, publish, groups = None, package_lock = None, package_locks = [], package_inputs = [], **kwargs):
    for option in ["contract_only", "package_build", "resolve_references", "infer_references", "compile_membership", "qualification_cache", "seed_build_cache"]:
        if option in kwargs:
            fail("%s was retired. Use msbuild_contract for build-time JSON." % option)
    if "qualification" in kwargs:
        fail("Use qualification_mode instead of qualification")
    if "command" in kwargs or "nuget_update" in kwargs:
        fail("Use msbuild_init, msbuild_update or msbuild_nuget_update for workspace commands")
    require_static(projects = projects, srcs = srcs, qualification_mode = qualification_mode, package_lock = package_lock, package_locks = package_locks)
    if not publish and not (srcs or groups):
        fail("msbuild_contract requires a complete srcs workspace snapshot or a project group")
    if srcs != None and not srcs:
        fail("Cached sync requires a nonempty srcs workspace snapshot")
    if not (projects or groups):
        fail("Sync requires at least one entry project or a project group")
    projects = projects or []
    for project in projects:
        if not safe_relative_path(project) or not project.lower().endswith((".csproj", ".vbproj", ".fsproj", ".proj", ".ilproj", ".sln", ".slnx")):
            fail("Expected a workspace-relative .csproj, .vbproj, .fsproj, .proj, .ilproj, .sln or .slnx path: " + project)

    if type(package_locks) not in ["list", "tuple"]:
        fail("package_locks must be a list of inventory labels")
    locks = ([package_lock] if package_lock != None else []) + list(package_locks)
    if qualification_mode == "auto":
        plain = not (publish or locks or package_inputs or kwargs.get("mappings") or kwargs.get("inputs") or
                     kwargs.get("build_inputs") or kwargs.get("bindings"))
        if not plain or not all([project.lower().endswith(".csproj") for project in projects]):
            qualification_mode = "full" if locks or srcs or groups else "none"
    elif qualification_mode not in QUALIFICATION_FLAGS:
        fail("qualification_mode must be auto or one of: " + ", ".join(QUALIFICATION_FLAGS.keys()))
    elif qualification_mode == "membership":
        require_static(package_inputs = package_inputs)
        for key in ["inputs", "build_inputs", "bindings", "mappings"]:
            require_static(**{key: kwargs.get(key)})
            if kwargs.get(key):
                fail("membership qualification does not allow " + key)
        if publish or locks or package_inputs or any([not project.lower().endswith(".csproj") for project in projects]):
            fail("membership qualification requires a package-free C# msbuild_contract")
    elif qualification_mode == "inferred":
        require_static(package_inputs = package_inputs)
        if not ((srcs or groups) and package_lock) or package_inputs:
            fail("inferred qualification requires declared sources and a locked graph without custom package inputs")

    # The first inventory is the default only when explicitly named. Preserve
    # apparent external labels across Bazel canonical-name changes.
    labels = [native.package_relative_label(lock) for lock in locks]
    if len({label: True for label in labels}) != len(labels):
        fail("Declare each package lock only once across package_lock and package_locks")
    default_lock = ""
    if package_lock != None:
        default_lock = package_lock if type(package_lock) == "string" and package_lock.startswith("@") and not package_lock.startswith("@@") else str(labels[0])
    common = dict(
        name = name,
        qualification_mode = qualification_mode,
        default_package_lock = default_lock,
        package_locks = labels,
        package_inputs = package_inputs,
        **kwargs,
    )
    if groups:
        _grouped_contract(groups = groups, **common)
    elif not publish:
        _prepared_contract(projects = projects, srcs = srcs, **common)
    elif srcs:
        _prepared_sync(projects = projects, srcs = srcs, **common)
    else:
        _live_sync(projects = projects, **common)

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
    _nuget_update(name = name, projects = projects, output = output, configuration = configuration, framework = framework, mappings = mappings, **kwargs)

def _explain_impl(ctx):
    target = ctx.attr.target
    if not target.startswith("//"):
        fail("Use a workspace target such as //:app")
    if windows_target(ctx):
        request = ctx.actions.declare_file(ctx.label.name + ".launch.json")
        ctx.actions.write(request, json.encode({"command": "explain", "target": target}))
        return windows_launcher(ctx, request, [], depset())
    tc = ctx.toolchains[_TOOLCHAIN]
    target_sdk(ctx, tc, "Managed msbuild_explain")
    host = ctx.toolchains[_RUNTIME_TOOLCHAIN].runtime
    if host.launch_mode != "dotnet":
        fail("msbuild_explain requires a dotnet runtime toolchain")
    host_inputs = _resolve_host_inputs(host)
    launcher = ctx.actions.declare_file(ctx.label.name)
    _write_shell_script(ctx, launcher, """#!/usr/bin/env bash
set -euo pipefail
%s
resolve_runfile %s
runner="$RULES_MSBUILD_RESOLVED_RUNFILE"
workspace="${BUILD_WORKSPACE_DIRECTORY:?Run with bazel run}"
%s
exec "$dotnet" "$runner" explain "$workspace" %s "$@"
""" % (
        _bash_dotnet_host_prelude(ctx, host_inputs.input, host_inputs.direct, host.entry_point),
        _quote(_runfile(ctx, tc.runner)),
        shell_env_exports(DOTNET_ISOLATED_ENV | managed_launcher_env(ctx, tc)),
        _quote(target),
    ))
    return [_shell_default_info(ctx, launcher, [host_inputs.input, tc.runner], transitive_files = depset(transitive = [host_inputs.files, tc.runner_support]))]

_explain = rule(
    implementation = _explain_impl,
    executable = True,
    toolchains = LAUNCH_TOOLCHAINS,
    attrs = {
        "target": attr.string(mandatory = True),
    } | _shell_launcher_attrs(),
)

def msbuild_explain(name, target, **kwargs):
    """Compare workspace inputs recorded by Bazel for a local build target."""
    _explain(name = name, target = target, **kwargs)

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
        _workspace_command(name = target, arguments = ["packages" if packages else "graph", mode], command = "update", **kwargs)
