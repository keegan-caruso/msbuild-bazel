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

def _metadata(ctx, shared, managed, native):
    name = ctx.attr.framework_name
    version = ctx.attr.version
    rid = ctx.attr.runtime_identifier
    moniker = ctx.attr.target_framework_moniker
    target = moniker + "/" + rid
    identity = name + ".Runtime." + rid + "/" + version
    assets = {
        "runtime": {assembly: {} for assembly in managed},
        "native": {file: {} for file, info in native.items() if info["path"].startswith(shared + "/")},
    }
    deps = {
        "runtimeTarget": {"name": target, "signature": ""},
        "compilationOptions": {},
        "targets": {moniker: {}, target: {identity: assets}},
        "libraries": {identity: {"type": "package", "serviceable": False, "sha512": ""}},
    }
    options = {"tfm": ctx.attr.target_framework}
    if name == "Microsoft.AspNetCore.App":
        options["rollForward"] = "LatestPatch"
        options["framework"] = {"name": "Microsoft.NETCore.App", "version": version}
    if "\n" in ctx.attr.build_id or "\r" in ctx.attr.build_id:
        fail("Runtime build ID must be one line")
    entries = []
    for suffix, content in [
        (name + ".deps.json", json.encode_indent(deps) + "\n"),
        (name + ".runtimeconfig.json", json.encode_indent({"runtimeOptions": options}) + "\n"),
        (".version", ctx.attr.build_id + "\n" + version + "\n"),
    ]:
        file = ctx.actions.declare_file(ctx.label.name + ".metadata/" + suffix)
        ctx.actions.write(file, content)
        entries.append((file, shared + "/" + suffix))
    return entries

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
    layout_entries.extend(_metadata(ctx, shared, managed, native))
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
    provenance.update({
        "framework": ctx.attr.version,
        "platform": ctx.attr.runtime_identifier,
        "managed": managed,
        "native": native,
    })
    ctx.actions.write(request, json.encode({
        "output": output.path,
        "receipt": {
            "path": _safe(ctx.attr.build_info),
            "metadata": provenance,
            "sha256": {"graphContractSha256": graph.contract.path},
        },
    }))
    artifact_action(
        ctx,
        arguments = ["layout", request.path, args],
        inputs = products + [graph.contract, request] + [file for file, _path in layout_entries],
        transitive = transitive,
        outputs = [output],
        # Released layout helpers ignore receipts. The graph contract can be a generated file.
        mode = "managed",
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
