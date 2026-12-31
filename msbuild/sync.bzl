"""Project synchronization for build actions and explicit workspace updates."""

load("//msbuild:groups.bzl", "ProjectGroupInfo")
load("//msbuild/private:defaults.bzl", "DOTNET_ISOLATED_ENV", "EXECUTION_TOOLCHAINS", "SingleNodeSettingInfo", "shell_env_exports")
load("//msbuild/private:macro.bzl", "require_static")
load("//msbuild/private:native_tools.bzl", "ARTIFACT_TOOLCHAINS", "LAUNCH_TOOLCHAINS", "NATIVE_TOOLS", "managed_launcher_env", "target_native_tools", "target_sdk", "windows_launcher", "windows_tools")
load("//msbuild/private:paths.bzl", "safe_relative_path", _RUNTIME_TOOLCHAIN = "RUNTIME_TOOLCHAIN", _TOOLCHAIN = "TOOLCHAIN", _quote = "quote", _runfile = "runfile")
load("//msbuild/private:providers.bzl", "MSBuildBindingInfo", "MSBuildPackageInfo", "MSBuildPackageLockInfo")
load("//msbuild/private:sdk_bootstrap.bzl", "bootstrap_project")
load("//msbuild/private:shell_launcher.bzl", _SHELL_LAUNCHER_TOOLCHAINS = "SHELL_LAUNCHER_TOOLCHAINS", _bash_dotnet_host_prelude = "bash_dotnet_host_prelude", _resolve_host_inputs = "resolve_host_inputs", _shell_default_info = "shell_default_info", _shell_launcher_attrs = "shell_launcher_attrs", _write_shell_script = "write_shell_script")
load("//msbuild/private:sync_preparation.bzl", "QUALIFICATION_FLAGS", "prepare_sync", "sync_launcher")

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
    setup = []
    for archive in archives.to_list():
        setup.append("resolve_runfile " + _quote(_runfile(ctx, archive)))
        setup.append('args+=(--sdk-archive "$RULES_MSBUILD_NATIVE_RUNFILE")')
    launcher = ctx.actions.declare_file(ctx.label.name)
    _write_shell_script(ctx, launcher, """#!/usr/bin/env bash
set -euo pipefail
%s
resolve_runfile %s
runner="$RULES_MSBUILD_NATIVE_RUNFILE"
workspace="${BUILD_WORKSPACE_DIRECTORY:-$PWD}"
if [[ $# -gt 0 && "$1" != -* ]]; then workspace="$1"; shift; fi
args=(inspect "$(native_path "$workspace")" "$DOTNET_ROOT/sdk/"%s)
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
    files = depset(transitive = [sdk.sdk, archives] + [package.validations for package in packages])
    return [_shell_default_info(ctx, launcher, [sdk.dotnet, payload], transitive_files = files)]

msbuild_inspect = rule(
    implementation = _inspect_impl,
    doc = "Run ProjectSync inspect [workspace] --output FILE directly or as a generator subprocess.",
    executable = True,
    toolchains = [_TOOLCHAIN] + LAUNCH_TOOLCHAINS + _SHELL_LAUNCHER_TOOLCHAINS,
    attrs = _shell_launcher_attrs() | {
        "sdk_packages": attr.label_list(providers = [MSBuildPackageInfo], doc = "Locked package SDKs to resolve offline, e.g. Microsoft.Build.Traversal."),
        "_runner": attr.label(default = Label("//tools/ProjectSync:runner"), cfg = "exec", allow_single_file = True),
    },
)

def _sync_impl(ctx):
    if ctx.label.package and ctx.attr._publish:
        fail("Declare Sync in the workspace root BUILD file")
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
    restore = "--package-build" in QUALIFICATION_FLAGS[ctx.attr.qualification]
    inventory = ctx.attr.package_lock[MSBuildPackageLockInfo] if restore and ctx.attr.package_lock and not ctx.attr.package_locks else None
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
    if ctx.attr.srcs or ctx.attr.groups:
        return prepare_sync(ctx, tc, payload, manifest, files, validations, producer_trees)
    return sync_launcher(ctx, tc, payload, manifest = manifest, files = files, validations = validations)

_SYNC_ATTRS = {
    "projects": attr.string_list(mandatory = True),
    "groups": attr.label_list(providers = [ProjectGroupInfo]),
    "srcs": attr.label_list(allow_files = True),
    "output": attr.string(default = "nuget.lock.json"),
    "nuget_update": attr.bool(),
    "command": attr.string(values = ["", "init", "update"]),
    "configuration": attr.string(default = "Release"),
    "framework": attr.string(),
    "qualification": attr.string(default = "none", values = QUALIFICATION_FLAGS.keys()),
    "infer_membership": attr.bool(),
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
}

_sync = rule(
    implementation = _sync_impl,
    executable = True,
    toolchains = [NATIVE_TOOLS, _TOOLCHAIN] + LAUNCH_TOOLCHAINS + _SHELL_LAUNCHER_TOOLCHAINS + EXECUTION_TOOLCHAINS,
    attrs = _SYNC_ATTRS | _shell_launcher_attrs() | {"_publish": attr.bool(default = True)},
)

_contract = rule(
    implementation = _sync_impl,
    toolchains = [_TOOLCHAIN] + EXECUTION_TOOLCHAINS,
    attrs = _SYNC_ATTRS | {"_publish": attr.bool(default = False)},
)

def msbuild_init(name, **kwargs):
    """Expose ProjectSync's create-only workspace initializer."""
    _sync(name = name, projects = [], command = "init", **kwargs)

def msbuild_sync(name, projects = None, *, srcs = None, **kwargs):
    """Publish graph.generated.json and graph.generated.bzl with bazel run.

    Args:
        name: Runnable target name, conventionally sync.
        projects: Workspace-relative project paths or a single .sln/.slnx.
        srcs: Optional complete authored workspace snapshot for cacheable preparation.
        **kwargs: Optional mappings, inputs, build_inputs, bindings, package_lock,
            package_locks, package_inputs, configuration, framework and common Bazel attributes.
    """
    if "qualification" in kwargs:
        fail("msbuild_sync selects qualification automatically. Remove qualification.")
    _declare_sync(_sync, name, projects, srcs, None, **kwargs)

def msbuild_contract(name, projects = None, *, srcs = None, group = None, groups = None, full_sync = False, **kwargs):
    """Build a JSON contract for msbuild_graph without publishing workspace files.

    Args:
        name: Build target name, conventionally contract.
        projects: Workspace-relative project paths or a single .sln/.slnx. Omit with group or groups.
        srcs: Complete authored workspace snapshot. Exclude generated declarations and outputs.
        group: Root msbuild_project_group supplying projects and sources instead.
        groups: Nonempty list of root groups sharing one contract per reachable group.
        full_sync: Read all source contents during Sync, even for a plain C# snapshot.
        **kwargs: Same optional bindings, configuration and Bazel attributes as msbuild_sync.
    """
    if "qualification" in kwargs:
        fail("msbuild_contract selects qualification automatically. Remove qualification.")
    if type(full_sync) != "bool":
        fail("full_sync must be a boolean")
    _declare_sync(_contract, name, projects, srcs, "auto" if full_sync else None, group = group, groups = groups, **kwargs)

def sync_for_testing(name, projects = None, *, srcs = None, qualification = None, **kwargs):
    """Exercise a specific Sync mode in repository tests."""
    _declare_sync(_sync, name, projects, srcs, qualification, **kwargs)

def contract_for_testing(name, projects = None, *, srcs = None, group = None, groups = None, qualification = None, **kwargs):
    """Exercise a specific contract qualification mode in repository tests."""
    _declare_sync(_contract, name, projects, srcs, qualification, group = group, groups = groups, **kwargs)

def _declare_sync(target, name, projects, srcs, qualification, group = None, groups = None, package_lock = None, package_locks = [], package_inputs = [], **kwargs):
    for option in ["contract_only", "package_build", "resolve_references", "infer_references", "compile_membership", "qualification_cache", "seed_build_cache"]:
        if option in kwargs:
            fail("%s was retired. Use msbuild_contract for build-time JSON." % option)
    require_static(projects = projects, group = group, groups = groups, srcs = srcs, qualification = qualification, package_lock = package_lock)
    if "command" in kwargs or "nuget_update" in kwargs:
        fail("Use msbuild_init, msbuild_update or msbuild_nuget_update for workspace commands")
    if group != None:
        if groups != None:
            fail("Specify only one of group or groups")
        groups = [group]
    if groups != None:
        if target != _contract or projects != None or srcs != None:
            fail("group or groups supplies projects and srcs on msbuild_contract only")
        if type(groups) not in ["list", "tuple"] or not groups:
            fail("groups must be a nonempty list of root project groups")
    if target == _contract and not (srcs or groups):
        fail("msbuild_contract requires a complete srcs workspace snapshot or a project group")
    if srcs != None and not srcs:
        fail("Cached sync requires a nonempty srcs workspace snapshot")
    if not (projects or groups):
        fail("Sync requires at least one entry project or a project group")
    projects = projects or []
    infer_membership = False
    if qualification == None:
        require_static(package_locks = package_locks)

        # Membership is safe only for a closed C# snapshot. ProjectSync verifies
        # the authored documents before accepting placeholder source files.
        plain = target == _contract and not (package_lock or package_locks or package_inputs or
                                             kwargs.get("mappings") or kwargs.get("inputs") or
                                             kwargs.get("build_inputs") or kwargs.get("bindings"))
        qualification = "auto" if package_lock or package_locks or srcs or groups else "none"
        infer_membership = plain and all([project.endswith(".csproj") for project in projects])
    if qualification not in QUALIFICATION_FLAGS:
        fail("qualification must be one of: " + ", ".join(QUALIFICATION_FLAGS.keys()))
    if qualification == "membership":
        require_static(package_locks = package_locks, package_inputs = package_inputs)
        for key in ["inputs", "build_inputs", "bindings", "mappings"]:
            require_static(**{key: kwargs.get(key)})
            if kwargs.get(key):
                fail("membership qualification does not allow " + key)
        if target != _contract or package_lock or package_locks or package_inputs or any([not project.endswith(".csproj") for project in projects]):
            fail("membership qualification requires a package-free C# msbuild_contract")
    if qualification == "inferred":
        require_static(package_inputs = package_inputs)
        if not ((srcs or groups) and package_lock) or package_inputs:
            fail("inferred qualification requires declared sources and a locked graph without custom package inputs")
    for project in projects:
        if not safe_relative_path(project) or not (project.endswith(".csproj") or project.endswith(".vbproj") or project.endswith(".fsproj") or project.endswith(".proj") or project.endswith(".ilproj") or project.endswith(".sln") or project.endswith(".slnx")):
            fail("Expected a workspace-relative .csproj, .vbproj, .fsproj, .proj, .ilproj, .sln or .slnx path: " + project)

    # Keep apparent external labels portable across Bazel canonical-name changes.
    lock_name = package_lock if type(package_lock) == "string" and package_lock.startswith("@") and not package_lock.startswith("@@") else ""
    target(
        name = name,
        projects = projects,
        srcs = srcs or [],
        groups = groups or [],
        qualification = qualification,
        infer_membership = infer_membership,
        package_lock_name = lock_name,
        package_lock = package_lock,
        package_locks = package_locks,
        package_inputs = package_inputs,
        **kwargs,
    )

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

def _explain_impl(ctx):
    target = ctx.attr.target
    if not target.startswith("//"):
        fail("Use a workspace target such as //:app")
    win_tools = windows_tools(ctx)
    tools = target_native_tools(ctx)
    if tools and tools.unified:
        if win_tools:
            request = ctx.actions.declare_file(ctx.label.name + ".launch.json")
            ctx.actions.write(request, json.encode({"command": "explain", "target": target}))
            return windows_launcher(ctx, win_tools, request, [], depset(), tool = "artifact_tools")
        launcher = ctx.actions.declare_file(ctx.label.name)
        _write_shell_script(ctx, launcher, """#!/usr/bin/env bash
set -euo pipefail
resolve_runfile %s
tool="$RULES_MSBUILD_RESOLVED_RUNFILE"
workspace="${BUILD_WORKSPACE_DIRECTORY:?Run with bazel run}"
case "$rules_msbuild_platform" in windows) workspace="$(native_path "$workspace")" ;; esac
exec "$tool" explain "$workspace" %s "$@"
""" % (_quote(_runfile(ctx, tools.artifact_tools)), _quote(target)))
        return [_shell_default_info(ctx, launcher, [tools.artifact_tools])]

    tc = ctx.toolchains[_TOOLCHAIN]
    sdk = target_sdk(ctx, tc, "Managed msbuild_explain")
    if win_tools:
        request = ctx.actions.declare_file(ctx.label.name + ".launch.json")
        ctx.actions.write(request, json.encode({
            "mode": "explain",
            "dotnet": _runfile(ctx, sdk.dotnet),
            "runner": _runfile(ctx, tc.runner),
            "version": sdk.sdk_version,
            "arguments": [target],
            "singleNode": False,
            "mappings": None,
            "prepared": None,
            "inputs": None,
        }))
        return windows_launcher(ctx, win_tools, request, [sdk.dotnet, tc.runner], depset(transitive = [sdk.runtime, tc.runner_support]), tool = "launcher", environment = managed_launcher_env(ctx, tc))

    runtime_tc = ctx.toolchains[_RUNTIME_TOOLCHAIN]
    if runtime_tc != None and runtime_tc.runtime.launch_mode == "dotnet":
        host = runtime_tc.runtime
        host_inputs = _resolve_host_inputs(host)
        entry_point = host.entry_point
    else:
        host_inputs = struct(direct = True, input = sdk.dotnet, files = sdk.runtime)
        entry_point = sdk.dotnet.basename
    launcher = ctx.actions.declare_file(ctx.label.name)
    _write_shell_script(ctx, launcher, """#!/usr/bin/env bash
set -euo pipefail
%s
resolve_runfile %s
runner="$RULES_MSBUILD_NATIVE_RUNFILE"
workspace="${BUILD_WORKSPACE_DIRECTORY:?Run with bazel run}"
case "$rules_msbuild_platform" in windows) workspace="$(native_path "$workspace")" ;; esac
%s
exec "$dotnet" "$runner" explain "$workspace" %s "$@"
""" % (
        _bash_dotnet_host_prelude(ctx, host_inputs.input, host_inputs.direct, entry_point),
        _quote(_runfile(ctx, tc.runner)),
        shell_env_exports(DOTNET_ISOLATED_ENV | managed_launcher_env(ctx, tc)),
        _quote(target),
    ))
    return [_shell_default_info(ctx, launcher, [host_inputs.input, tc.runner], transitive_files = depset(transitive = [host_inputs.files, tc.runner_support]))]

_explain = rule(
    implementation = _explain_impl,
    executable = True,
    toolchains = ARTIFACT_TOOLCHAINS + LAUNCH_TOOLCHAINS + _SHELL_LAUNCHER_TOOLCHAINS,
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
        _sync(name = target, projects = ["packages" if packages else "graph", mode], command = "update", **kwargs)
