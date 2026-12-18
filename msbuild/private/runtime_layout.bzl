"""Compose a shared framework from declared graph and native outputs."""

load("//msbuild:graph.bzl", "MSBuildGraphInfo")
load("//msbuild/private:native_tools.bzl", "NATIVE_TOOLS", "artifact_action")
load(":graph_artifacts.bzl", "layout_args", "runtime_inputs")
load(":layouts.bzl", "add_layout_input")
load(":paths.bzl", _TOOLCHAIN = "TOOLCHAIN")
load(":product.bzl", "MSBuildProductInfo")
load(":providers.bzl", "MSBuildLayoutInfo")

def _safe(value):
    if not value or value.startswith("/") or "\\" in value or any([part in ["", ".", ".."] for part in value.split("/")]):
        fail("Runtime layout requires a safe relative path: " + value)
    return value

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
        selections.append((directory + "/", assembly))

    def entries(file, expander):
        by_prefix = {prefix: [] for prefix, _ in selections}
        for child in expander.expand(file):
            relative = child.path[len(file.path) + 1:]
            parts = relative.split("/")
            for end in range(1, len(parts)):
                prefix = "/".join(parts[:end]) + "/"
                if prefix in by_prefix:
                    by_prefix[prefix].append((relative, child))
        result = []
        for prefix, assembly in selections:
            required = prefix + assembly
            result.append(json.encode({"source": file.path + "/" + required, "path": shared + "/" + assembly}))
            for relative, child in by_prefix[prefix]:
                if relative != required:
                    result.append(json.encode({"source": child.path, "path": shared + "/" + relative[len(prefix):]}))
        return result

    if graph.artifacts:
        selected = []
        for prefix, _assembly in selections:
            selected.extend(runtime_inputs(graph.artifacts, prefix[:-1], shared))
        args, products = layout_args(ctx, selected)
    else:
        products = [graph.directory]
        args = ctx.actions.args()
        args.use_param_file("@%s", use_always = True)
        args.set_param_file_format("multiline")
        args.add_all(products, map_each = entries, expand_directories = False, allow_closure = True)
    native = {}
    destinations = {}
    for target, path in ctx.attr.native.items():
        files = target[DefaultInfo].files.to_list()
        if len(files) != 1 or files[0].is_directory:
            fail("Native runtime members require one declared file per label")
        file = files[0]
        if file.basename in native or path in destinations:
            fail("Duplicate native runtime member: " + path)
        native[file.basename] = {"label": str(target.label), "path": _safe(path)}
        destinations[path] = True
        args.add(json.encode({"source": file.path, "path": path}))
    for target, path in ctx.attr.data.items():
        files = target[DefaultInfo].files.to_list()
        if len(files) != 1 or files[0].is_directory:
            fail("Runtime data requires one declared file per label")
        args.add(json.encode({"source": files[0].path, "path": _safe(path)}))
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
        inputs = products + [graph.contract, request] + ctx.files.native + ctx.files.data,
        outputs = [output],
        # Released helpers predate the ASP.NET Core framework dependency.
        managed = ctx.attr.framework_name == "Microsoft.AspNetCore.App",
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
    toolchains = [NATIVE_TOOLS, _TOOLCHAIN],
)
