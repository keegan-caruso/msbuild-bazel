"""Local project synchronization, invoked explicitly with bazel run."""

load("//msbuild:graph.bzl", "msbuild_graph_runner")
load("//msbuild/private:defaults.bzl", "EXECUTION_TOOLCHAINS", "SINGLE_NODE_ENV", "automatic", "single_node")
load("//msbuild/private:paths.bzl", _TOOLCHAIN = "TOOLCHAIN", _quote = "quote", _runfile = "runfile")
load("//msbuild/private:providers.bzl", "MSBuildBindingInfo", "MSBuildPackageLockInfo")
load("//msbuild/private:sdk_bootstrap.bzl", "bootstrap_project")
load("//msbuild/private:shell_launcher.bzl", _SHELL_TOOLCHAIN = "SHELL_TOOLCHAIN", _shell_launcher = "shell_launcher", _shell_launcher_attrs = "shell_launcher_attrs", _shell_runfiles = "shell_runfiles", _write_shell_script = "write_shell_script")
load("//msbuild/private:sync_preparation.bzl", "prepare_sync")

def _source_globs_impl(ctx):
    if ctx.attr.package_crossings:
        fail("Compile glob crosses a Bazel package; rerun sync: %s" % ctx.attr.package_crossings)
    actual = sorted([file.owner.package + "/" + file.owner.name if file.owner.package else file.owner.name for file in ctx.files.srcs])
    if actual != sorted(ctx.attr.expected) or any([not file.is_source for file in ctx.files.srcs]):
        expected = {path: True for path in ctx.attr.expected}
        found = {path: True for path in actual}
        fail("Source glob membership changed; rerun sync. Globs require source files. Missing: %s; added: %s" % (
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

def _sync_impl(ctx):
    if ctx.label.package:
        fail("msbuild_sync currently belongs in the workspace root BUILD file")
    if ctx.attr.nuget_update and ctx.attr.windows_isolation:
        fail("Windows sync isolation applies to declared-source msbuild_sync targets")
    if ctx.attr.nuget_update and ctx.attr.srcs:
        fail("NuGet updates resolve packages explicitly; srcs caching is only for msbuild_sync")
    tc = ctx.toolchains[_TOOLCHAIN]
    payload = ctx.actions.declare_directory(ctx.label.name + ".project-sync")
    bootstrap_project(
        ctx,
        tc.dotnet,
        ctx.file._project,
        depset(ctx.files._sources, transitive = [tc.sdk]),
        [payload],
        "MSBuildSyncBootstrap",
        private_home = False,
        reuse_sdk_assemblies = tc.reuse_sdk_assemblies and not ctx.attr.nuget_update,
    )
    mappings_setup = ""
    mappings_argument = ""
    if ctx.file.mappings:
        mappings_setup = "resolve_runfile " + _quote(_runfile(ctx, ctx.file.mappings)) + '\nmappings="$RULES_MSBUILD_NATIVE_RUNFILE"\n'
        mappings_argument = ' --mappings "$mappings"'
    if ctx.attr.nuget_update:
        launcher = ctx.actions.declare_file(ctx.label.name)
        _write_shell_script(ctx, launcher, """#!/usr/bin/env bash
set -euo pipefail
resolve_runfile %s
dotnet="$RULES_MSBUILD_RESOLVED_RUNFILE"
resolve_runfile %s
runner="$RULES_MSBUILD_NATIVE_RUNFILE"
export DOTNET_ROOT="${dotnet%%/*}"
case "$rules_msbuild_platform" in windows) export DOTNET_ROOT="$(native_path "$DOTNET_ROOT")" ;; esac
workspace="${BUILD_WORKSPACE_DIRECTORY:?Run with bazel run}"
case "$rules_msbuild_platform" in windows) workspace="$(native_path "$workspace")" ;; esac
%s
exec "$dotnet" "$runner" nuget-update "$workspace" "$DOTNET_ROOT" %s --output %s --configuration %s --sdk-version %s %s "$@"
""" % (
            _quote(_runfile(ctx, tc.dotnet)),
            _quote(_runfile(ctx, payload) + "/ProjectSync.dll"),
            mappings_setup,
            " ".join([_quote(project) for project in ctx.attr.projects]),
            _quote(ctx.attr.output),
            _quote(ctx.attr.configuration),
            _quote(tc.sdk_version),
            ("--framework " + _quote(ctx.attr.framework) if ctx.attr.framework else "") +
            mappings_argument,
        ))
        return [DefaultInfo(executable = _shell_launcher(ctx, launcher), runfiles = _shell_runfiles(ctx, files = [launcher, payload, tc.dotnet] + ([ctx.file.mappings] if ctx.file.mappings else []), transitive_files = tc.sdk))]
    if any([target in ctx.attr.inputs for target in ctx.attr.build_inputs]):
        fail("A producer cannot be both inputs and build_inputs")
    bound = []
    input_files = []
    for target, path in (ctx.attr.inputs | ctx.attr.build_inputs).items():
        files = target[DefaultInfo].files.to_list()
        if len(files) != 1:
            fail("sync inputs require exactly one file or directory tree per label")
        bound.append({"path": path, "label": str(target.label), "runfile": _runfile(ctx, files[0]), "directory": files[0].is_directory, "buildOnly": target in ctx.attr.build_inputs})
        input_files.extend(files)
    locks = {str(target.label): target for target in ctx.attr.package_locks + ([ctx.attr.package_lock] if ctx.attr.package_lock else [])}

    # Disposable Restore already expands these archives in a private package root.
    inventory = ctx.attr.package_lock[MSBuildPackageLockInfo] if ctx.attr.package_build and ctx.attr.package_lock and not ctx.attr.package_locks else None
    archives = getattr(inventory, "archive_by_directory", None)
    validations = inventory.validations if archives else depset()
    if archives:
        package_files = inventory.archives.to_list()
        by_path = archives
    else:
        package_files = depset(transitive = [target[MSBuildPackageLockInfo].files for target in locks.values()]).to_list()
        by_path = {file.path: file for file in package_files}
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
    packages = [{"id": row["id"], "version": row["version"], "runfile": _runfile(ctx, by_path[row["directory"]]), "archive": bool(archives)} for row in identities.values()]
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
    if ctx.attr.srcs:
        return [prepare_sync(ctx, tc, payload, manifest, input_files + package_files + binding_files, validations)]
    launcher = ctx.actions.declare_file(ctx.label.name)
    _write_shell_script(ctx, launcher, """#!/usr/bin/env bash
set -euo pipefail
if [[ -z "${BUILD_WORKSPACE_DIRECTORY:-}" ]]; then
    echo 'Run this target with bazel run from the application workspace.' >&2
    exit 1
fi
resolve_runfile %s
dotnet="$RULES_MSBUILD_RESOLVED_RUNFILE"
resolve_runfile %s
runner="$RULES_MSBUILD_NATIVE_RUNFILE"
resolve_runfile %s
inputs="$RULES_MSBUILD_NATIVE_RUNFILE"
export DOTNET_ROOT="${dotnet%%/*}"
case "$rules_msbuild_platform" in windows) export DOTNET_ROOT="$(native_path "$DOTNET_ROOT")" ;; esac
export DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_CLI_USE_MSBUILD_SERVER=false MSBUILDUSESERVER=0
workspace="$BUILD_WORKSPACE_DIRECTORY"
case "$rules_msbuild_platform" in windows) workspace="$(native_path "$workspace")" ;; esac
%s
%s
exec "$dotnet" "$runner" "$workspace" "$DOTNET_ROOT/sdk/"%s %s %s %s --inputs "$inputs" --runfiles "$runfiles_context" "$@"
""" % (
        _quote(_runfile(ctx, tc.dotnet)),
        _quote(_runfile(ctx, payload) + "/ProjectSync.dll"),
        _quote(_runfile(ctx, manifest)),
        mappings_setup,
        "export %s=1" % SINGLE_NODE_ENV if single_node(ctx) else "",
        _quote(tc.sdk_version),
        " ".join([_quote(project) for project in ctx.attr.projects]),
        mappings_argument,
        "--configuration " + _quote(ctx.attr.configuration) + (" --framework " + _quote(ctx.attr.framework) if ctx.attr.framework else "") + (" --package-build" if ctx.attr.package_build else "") + (" --resolve-references" if ctx.attr.resolve_references else "") + "".join([" --package-input " + _quote(path) for path in ctx.attr.package_inputs]),
    ))
    return [DefaultInfo(
        executable = _shell_launcher(ctx, launcher),
        runfiles = _shell_runfiles(ctx, files = [launcher, payload, tc.dotnet, manifest] + input_files + package_files + binding_files + ([ctx.file.mappings] if ctx.file.mappings else []), transitive_files = depset(transitive = [tc.sdk, validations])),
    )]

_sync = rule(
    implementation = _sync_impl,
    executable = True,
    toolchains = [_TOOLCHAIN, config_common.toolchain_type(_SHELL_TOOLCHAIN, mandatory = False)] + EXECUTION_TOOLCHAINS,
    attrs = {
        "projects": attr.string_list(mandatory = True),
        "srcs": attr.label_list(allow_files = True),
        "windows_isolation": attr.bool(),
        "output": attr.string(default = "nuget.lock.json"),
        "nuget_update": attr.bool(),
        "configuration": attr.string(default = "Release"),
        "framework": attr.string(),
        "package_build": attr.bool(),
        "resolve_references": attr.bool(),
        "infer_references": attr.bool(),
        "qualification_cache": attr.int(default = -1, values = [-1, 0, 1]),
        "seed_build_cache": attr.int(default = -1, values = [-1, 0, 1]),
        "seed_runner": attr.label(allow_single_file = True, cfg = "exec"),
        "package_inputs": attr.string_list(),
        "bindings": attr.label_list(providers = [MSBuildBindingInfo], cfg = "exec"),
        "inputs": attr.label_keyed_string_dict(allow_files = True),
        "build_inputs": attr.label_keyed_string_dict(allow_files = True),
        "package_lock": attr.label(providers = [MSBuildPackageLockInfo]),
        "package_lock_name": attr.string(),
        "package_locks": attr.label_list(providers = [MSBuildPackageLockInfo]),
        "mappings": attr.label(allow_single_file = [".json"]),
        "_sources": attr.label(default = Label("//tools/ProjectSync:sources")),
        "_project": attr.label(default = Label("//tools/ProjectSync:ProjectSync.csproj"), allow_single_file = True),
    } | _shell_launcher_attrs(),
)

def msbuild_sync(name, projects, mappings = None, inputs = {}, package_lock = None, bindings = [], package_locks = [], configuration = "Release", framework = "", package_build = None, package_inputs = [], resolve_references = None, build_inputs = {}, srcs = None, qualification_cache = None, seed_build_cache = None, windows_isolation = False, infer_references = False, **kwargs):
    """Declare a tool that evaluates local projects and writes graph.generated.json and graph.generated.bzl.

    Args:
        name: Runnable target name, conventionally sync.
        projects: Workspace-relative project paths or a single .sln/.slnx, not labels. References are discovered at run time.
        srcs: Optional complete authored workspace snapshot. Bazel caches preparation; use inputs for generated producers. Exclude generated declarations and build outputs.
        windows_isolation: Run declared-source preparation in a native Windows x64 or ARM64 AppContainer with a matching SDK.
        configuration: Graph configuration, default Release.
        framework: Optional graph target framework; empty builds declared frameworks.
        package_build: Offline Restore/package evaluation. Defaults on with closed package inventories or complete srcs; False disables it.
        seed_build_cache: Defaults on with eligible qualification caching; False disables publication. Consumers require matching Linux stable paths.
        qualification_cache: Defaults on with srcs, reference qualification, a qualified execution platform and a configured project HTTP endpoint. False disables it.
        infer_references: Use evaluated SDK project outputs and resolved package assets for reviewed locked C# graphs.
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
    if any([label in inputs for label in build_inputs]):
        fail("A producer cannot be both inputs and build_inputs")
    if windows_isolation and (not srcs or qualification_cache == True or seed_build_cache == True):
        fail("Windows sync isolation requires declared srcs and fresh local qualification")
    if srcs != None and not srcs:
        fail("Cached sync requires a nonempty srcs workspace snapshot")
    if not projects:
        fail("msbuild_sync requires at least one entry project")
    if package_build == None:
        package_build = bool(package_lock or package_locks or srcs)
    if resolve_references == None:
        resolve_references = package_build
    if infer_references:
        if not (srcs and package_lock and package_build and resolve_references) or qualification_cache or seed_build_cache or windows_isolation or package_inputs:
            fail("infer_references requires declared sources and a locked graph without custom package inputs, isolation or qualification caching")
        qualification_cache = False
        seed_build_cache = False
    if seed_build_cache == True and (not srcs or not resolve_references or not package_build):
        fail("seed_build_cache requires srcs, resolve_references and package_build")
    if seed_build_cache == True and qualification_cache == False:
        fail("seed_build_cache requires qualification_cache")
    if qualification_cache == True and (not srcs or not resolve_references):
        fail("qualification_cache requires srcs and resolve_references")
    if resolve_references and not package_build:
        fail("resolve_references requires package_build for private offline Restore and qualification Build")
    for project in projects:
        if project.startswith("/") or "\\" in project or any([part in ["", ".", ".."] for part in project.split("/")]) or not (project.endswith(".csproj") or project.endswith(".vbproj") or project.endswith(".fsproj") or project.endswith(".proj") or project.endswith(".ilproj") or project.endswith(".sln") or project.endswith(".slnx")):
            fail("Expected a workspace-relative .csproj, .vbproj, .fsproj, .proj, .ilproj, .sln or .slnx path: " + project)

    # Keep apparent external labels portable across Bazel canonical-name changes.
    lock_name = package_lock if type(package_lock) == "string" and package_lock.startswith("@") and not package_lock.startswith("@@") else ""
    seed_runner = seed_build_cache != False and qualification_cache != False and bool(srcs) and resolve_references
    if windows_isolation or seed_runner:
        msbuild_graph_runner(name = name + "_seed_runner")
    _sync(name = name, seed_runner = ":" + name + "_seed_runner" if windows_isolation or seed_runner else None, windows_isolation = windows_isolation, projects = projects, srcs = srcs or [], package_lock_name = lock_name, configuration = configuration, framework = framework, package_build = package_build, package_inputs = package_inputs, resolve_references = resolve_references, infer_references = infer_references, qualification_cache = automatic(qualification_cache), seed_build_cache = automatic(seed_build_cache), mappings = mappings, inputs = inputs, build_inputs = build_inputs, package_lock = package_lock, package_locks = package_locks, bindings = bindings, **kwargs)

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
    if not projects:
        fail("msbuild_nuget_update requires entry projects")
    _sync(name = name, projects = projects, output = output, configuration = configuration, framework = framework, mappings = mappings, nuget_update = True, **kwargs)
