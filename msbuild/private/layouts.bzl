"""Artifact layouts, runtime hosts."""

load("//msbuild/private:artifact_tools.bzl", "ARTIFACT_TOOLCHAINS", "artifact_action")
load(":graph_artifacts.bzl", "layout_param_args")
load(":paths.bzl", "safe_relative_path")
load(":product.bzl", "MSBuildProductInfo", "product", "product_attrs")
load(":providers.bzl", "MSBuildLayoutInfo", "MSBuildRuntimeInfo")

visibility(["//msbuild"])

def add_layout_input(args, source, destination):
    """Expand Bazel-declared children into a layout manifest.

    Args:
        args: Multiline argument file.
        source: File or tree artifact.
        destination: Relative path inside the layout.
    """

    def entries(file, expander):
        if not file.is_directory:
            return [json.encode({"source": file.path, "path": destination})]
        prefix = "" if destination == "." else destination + "/"
        return [json.encode({"source": "", "path": destination, "directory": True})] + [
            json.encode({"source": child.path, "path": prefix + child.path[len(file.path) + 1:]})
            for child in expander.expand(file)
        ]

    args.add_all([source], map_each = entries, expand_directories = False, allow_closure = True)

def _layout(ctx):
    output = ctx.actions.declare_directory(ctx.label.name + ".layout")
    request = ctx.actions.declare_file(ctx.label.name + ".layout.json")
    args = layout_param_args(ctx)
    inputs = [request]
    static_files = {}
    for target, path in ctx.attr.paths.items():
        files = target[DefaultInfo].files.to_list()
        if len(files) != 1:
            fail("Layout paths require exactly one file or directory per label")
        add_layout_input(args, files[0], path)
        inputs.append(files[0])
        if not files[0].is_directory and safe_relative_path(path):
            static_files[path] = files[0]

    # Tree expansion and duplicate destination checks require the layout action.
    if len(static_files) != len(ctx.attr.paths):
        static_files = {}
    ctx.actions.write(request, json.encode({"output": output.path}))

    artifact_action(
        ctx,
        arguments = ["layout", request.path, args],
        inputs = inputs,
        outputs = [output],
        mnemonic = "MSBuildLayout",
    )
    return [DefaultInfo(files = depset([output])), MSBuildLayoutInfo(directory = output, static_files = static_files)]

msbuild_layout = rule(implementation = _layout, attrs = {"paths": attr.label_keyed_string_dict(allow_files = True)}, toolchains = ARTIFACT_TOOLCHAINS)

def _in_place_host(layout, path, data):
    members = getattr(layout, "static_files", {})
    entry = members.get(path)
    if not entry or entry.basename != path:
        fail("in_place_runfiles requires a complete static layout with an unrenamed " + path)

    # The muxer probes beside its executable. Preserve both physical paths
    # (manifest lookup) and logical paths (runfiles directory lookup).
    physical = entry.path.removesuffix(path)
    logical = entry.short_path.removesuffix(path)
    for destination, file in members.items():
        if file.path != physical + destination or file.short_path != logical + destination:
            fail("in_place_runfiles requires files already rooted beside " + path + ": " + destination)
    return struct(dotnet = entry, files = depset(members.values(), transitive = data))

def _runtime(ctx):
    path = ctx.attr.entry_point
    if not safe_relative_path(path):
        fail("Runtime entry_point must be a safe relative path")
    for name in ctx.attr.env:
        if not name or any([c not in "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_" for c in name.elems()]) or name.startswith("DOTNET_ROOT") or name in ["DOTNET_HOST_PATH", "DOTNET_MULTILEVEL_LOOKUP", "CORE_ROOT"]:
            fail("Reserved or invalid runtime environment variable: " + name)
    if MSBuildProductInfo in ctx.attr.layout:
        identity = ctx.attr.layout[MSBuildProductInfo]
        if ctx.attr.version and ctx.attr.version != identity.runtime_version:
            fail("Runtime version does not match the produced layout")
        if ctx.attr.runtime_identifier and ctx.attr.runtime_identifier != identity.runtime_identifier:
            fail("Runtime platform does not match the produced layout")
        if ctx.attr.frameworks or ctx.attr.source_revision or ctx.attr.integrity:
            fail("Runtime metadata is inherited from the produced layout")
    else:
        identity = product(ctx, ctx.attr.version)
    layout = ctx.attr.layout[MSBuildLayoutInfo]
    directory = layout.directory
    data = [target[DefaultInfo].files for target in ctx.attr.data]
    files = depset([directory], transitive = data)
    runfiles_host = None
    if ctx.attr.in_place_runfiles:
        if ctx.file.runfiles_entry or ctx.attr.runfiles_files:
            fail("in_place_runfiles cannot be combined with runfiles_entry or runfiles_files")
        if ctx.attr.launch_mode != "dotnet" or path not in ["dotnet", "dotnet.exe"]:
            fail("in_place_runfiles requires launch_mode = dotnet and entry_point = dotnet or dotnet.exe")
        runfiles_host = _in_place_host(layout, path, data)
    elif ctx.file.runfiles_entry or ctx.attr.runfiles_files:
        if not ctx.file.runfiles_entry or not ctx.files.runfiles_files:
            fail("runfiles_entry and runfiles_files must be provided together")
        if ctx.file.runfiles_entry.basename != path:
            fail("runfiles_entry basename must match entry_point: " + path)
        root = ctx.file.runfiles_entry.dirname + "/"
        for file in ctx.files.runfiles_files:
            if file != ctx.file.runfiles_entry and not file.path.startswith(root):
                fail("runfiles_files must be rooted beside runfiles_entry: " + file.path)
        runfiles_host = struct(
            dotnet = ctx.file.runfiles_entry,
            files = depset(
                [ctx.file.runfiles_entry],
                transitive = [target[DefaultInfo].files for target in ctx.attr.runfiles_files] + data,
            ),
        )
    return [DefaultInfo(files = files), identity, MSBuildRuntimeInfo(
        product = identity,
        directory = directory,
        entry_point = path,
        launch_mode = ctx.attr.launch_mode,
        runtime_identifier = identity.runtime_identifier,
        version = identity.runtime_version,
        runfiles_host = runfiles_host,
        environment = ctx.attr.env,
        files = files,
    )]

msbuild_runtime = rule(implementation = _runtime, attrs = product_attrs() | {
    "layout": attr.label(mandatory = True, providers = [MSBuildLayoutInfo]),
    "entry_point": attr.string(mandatory = True),
    "launch_mode": attr.string(default = "dotnet", values = ["dotnet", "corerun"]),
    "runtime_identifier": attr.string(),
    "version": attr.string(),
    "env": attr.string_dict(),
    "data": attr.label_list(allow_files = True),
    "in_place_runfiles": attr.bool(doc = "Run a static dotnet layout directly from its original, unrenamed files."),
    "runfiles_entry": attr.label(allow_single_file = True),
    "runfiles_files": attr.label_list(allow_files = True),
})
