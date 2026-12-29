"""Compose a shared framework from declared graph and native outputs."""

load("//msbuild:graph.bzl", "MSBuildGraphInfo")
load("//msbuild/private:native_tools.bzl", "ARTIFACT_TOOLCHAINS", "artifact_action")
load(":graph_artifacts.bzl", "runtime_layout_args", "workspace_selection_args")
load(":layouts.bzl", "add_layout_input")
load(":paths.bzl", "require_safe_relative_path")
load(":product.bzl", "MSBuildProductInfo")
load(":providers.bzl", "MSBuildLayoutInfo")

def _safe(value):
    return require_safe_relative_path(value, "Runtime layout requires a safe relative path")

def _layout_entry(row):
    file, path = row
    return json.encode({"source": file.path, "path": path})

def _runtime_layout(ctx):
    graph = ctx.attr.graph[MSBuildGraphInfo]
    shared = "shared/" + _safe(ctx.attr.framework_name) + "/" + _safe(ctx.attr.version)
    if "/" in ctx.attr.framework_name or "/" in ctx.attr.version:
        fail("Framework name and version must be single path components")
    if not ctx.attr.projects:
        fail("Runtime layout requires explicit configured projects")
    selections = []
    managed = {}
    for key in ctx.attr.projects:
        if key not in graph.projects:
            fail("Unknown runtime graph project: " + key)
        directory, assembly, kind = graph.projects[key]
        if kind != "Library" or not assembly.endswith(".dll") or "/" in assembly:
            fail("Runtime projects must produce library assemblies: " + key)
        if assembly in managed:
            fail("Duplicate runtime assembly: " + assembly)
        project, framework = key.rsplit("|", 1)
        managed[assembly] = {"project": project, "framework": framework, "path": _safe(directory) + "/" + _safe(assembly)}
        selections.append((directory + "/", assembly, shared))

    if graph.artifacts:
        args, products, transitive = runtime_layout_args(ctx, graph.artifacts, [(prefix[:-1], destination) for prefix, _assembly, destination in selections])
    else:
        transitive = []
        products = [graph.directory]
        args = workspace_selection_args(ctx, graph.directory, selections)
    native = {}
    destinations = {}
    layout_entries = []
    for target, path in ctx.attr.native.items():
        files = target[DefaultInfo].files.to_list()
        if len(files) != 1 or files[0].is_directory:
            fail("Native runtime members require one declared file per label")
        file = files[0]
        if file.basename in native or path in destinations:
            fail("Duplicate native runtime member: " + path)
        native[file.basename] = {"label": str(target.label), "path": _safe(path)}
        destinations[path] = True
        layout_entries.append((file, path))
    for target, path in ctx.attr.data.items():
        files = target[DefaultInfo].files.to_list()
        if len(files) != 1 or files[0].is_directory:
            fail("Runtime data requires one declared file per label")
        layout_entries.append((files[0], _safe(path)))
    args.add_all(layout_entries, map_each = _layout_entry, expand_directories = False)
    output = ctx.actions.declare_directory(ctx.label.name + ".layout")
    request = ctx.actions.declare_file(ctx.label.name + ".runtime-layout.json")
    provenance = json.decode(ctx.attr.provenance)
    if type(provenance) != "dict":
        fail("Runtime provenance must be a JSON object")
    base = ctx.attr.base_layout
    frameworks = [ctx.attr.framework_name]
    signed = provenance.get("signed")
    ready_to_run = provenance.get("readyToRun")
    for key in ["signed", "readyToRun"]:
        if key in provenance and type(provenance[key]) != "bool":
            fail("Runtime provenance requires a boolean for " + key)
    if base:
        identity = base[MSBuildProductInfo]
        if identity.runtime_version != ctx.attr.version:
            fail("Base runtime version does not match")
        if identity.runtime_identifier != ctx.attr.runtime_identifier:
            fail("Base runtime platform does not match")
        if identity.frameworks != ["Microsoft.NETCore.App"] or ctx.attr.framework_name != "Microsoft.AspNetCore.App":
            fail("ASP.NET Core requires a Microsoft.NETCore.App base layout")
        frameworks = identity.frameworks + frameworks
        if signed != identity.signed:
            signed = None
        if ready_to_run != identity.ready_to_run:
            ready_to_run = None
        provenance["baseSourceCommit"] = identity.source_revision
        provenance["baseIntegrity"] = identity.integrity
        directory = base[MSBuildLayoutInfo].directory
        add_layout_input(args, directory, ".")
        products = products + [directory]
    ctx.actions.write(request, json.encode({
        "output": output.path,
        "shared": shared,
        "frameworkName": ctx.attr.framework_name,
        "version": ctx.attr.version,
        "targetFramework": ctx.attr.target_framework,
        "targetFrameworkMoniker": ctx.attr.target_framework_moniker,
        "runtimeIdentifier": ctx.attr.runtime_identifier,
        "buildId": ctx.attr.build_id,
        "buildInfo": _safe(ctx.attr.build_info),
        "graphContract": graph.contract.path,
        "managed": managed,
        "native": native,
        "provenance": provenance,
    }))
    artifact_action(
        ctx,
        arguments = ["runtime-layout", request.path, args],
        inputs = products + [graph.contract, request] + [file for file, _path in layout_entries],
        transitive = transitive,
        outputs = [output],
        # Released helpers predate the ASP.NET Core framework dependency.
        mode = "unified" if ctx.attr.framework_name == "Microsoft.AspNetCore.App" else "artifact_tools",
        mnemonic = "MSBuildRuntimeLayout",
    )
    identity = MSBuildProductInfo(
        sdk_version = None,
        runtime_identifier = ctx.attr.runtime_identifier,
        runtime_version = ctx.attr.version,
        frameworks = frameworks,
        source_revision = provenance.get("sourceCommit"),
        integrity = None,
        signed = signed,
        ready_to_run = ready_to_run,
    )
    return [DefaultInfo(files = depset([output])), MSBuildLayoutInfo(directory = output), identity]

msbuild_runtime_layout = rule(
    implementation = _runtime_layout,
    attrs = {
        "graph": attr.label(providers = [MSBuildGraphInfo], mandatory = True),
        "projects": attr.string_list(mandatory = True),
        "base_layout": attr.label(providers = [MSBuildLayoutInfo, MSBuildProductInfo]),
        "native": attr.label_keyed_string_dict(allow_files = True),
        "data": attr.label_keyed_string_dict(allow_files = True),
        "framework_name": attr.string(default = "Microsoft.NETCore.App"),
        "version": attr.string(mandatory = True),
        "target_framework": attr.string(mandatory = True),
        "target_framework_moniker": attr.string(mandatory = True),
        "runtime_identifier": attr.string(mandatory = True),
        "build_id": attr.string(),
        "build_info": attr.string(default = "runtime-build.json"),
        "provenance": attr.string(default = "{}", doc = "JSON build facts; graph and producer identities are added by the action."),
    },
    toolchains = ARTIFACT_TOOLCHAINS,
)
