"""A downstream rule using only the documented provider API."""

load("@rules_msbuild//msbuild:defs.bzl", "MSBuildBindingInfo", "MSBuildGraphInfo", "MSBuildLayoutInfo", "MSBuildPackageInfo", "MSBuildPackageLockInfo", "MSBuildProductInfo", "MSBuildRuntimeInfo")

def _consumer(ctx):
    outputs = []
    for target in [ctx.attr.ordinary, ctx.attr.grouped, ctx.attr.split, ctx.attr.partial]:
        graph = target[MSBuildGraphInfo]
        if graph.target != "Build" or graph.contract.is_directory or graph.dotnet.is_directory or type(graph.sdk) != "depset":
            fail("Invalid graph inputs for %s" % target.label)
        outputs.append(graph.contract)
        if target == ctx.attr.partial:
            if graph.directory != None:
                fail("Partial publication exposed a workspace")
        else:
            if not graph.directory.is_directory:
                fail("Expected a workspace tree")
            outputs.append(graph.directory)
        if target == ctx.attr.ordinary:
            if graph.projects or not graph.intermediates.is_directory:
                fail("Expected deferred project selection and retained intermediates")
            outputs.append(graph.intermediates)
        elif graph.intermediates != None:
            fail("Unexpected intermediate export")
        if target in [ctx.attr.split, ctx.attr.partial]:
            if graph.projects["Library/Library.csproj|net11.0"] != ["Library/bin/Release/net11.0", "Library.dll", "Library"]:
                fail("Unexpected configured output")

    layout = ctx.attr.layout[MSBuildLayoutInfo]
    if not layout.directory.is_directory or getattr(layout, "static_files", {}):
        fail("Expected a graph layout tree")
    if ctx.attr.static_layout[MSBuildLayoutInfo].static_files["config.json"] != ctx.file.config:
        fail("Missing static layout entry")
    binding = ctx.attr.binding[MSBuildBindingInfo]
    if binding.property_name != "TaskPath" or binding.tool.entry_point != "config.json" or binding.tool.files.to_list() != [binding.tool.directory]:
        fail("Incomplete tool binding")

    package = ctx.attr.nuget[MSBuildPackageInfo]
    lock = ctx.attr.lock[MSBuildPackageLockInfo]
    if (package.id, package.version) != ("Number", "1.0.0") or not package.directory.is_directory:
        fail("Wrong NuGet package")
    for info in [package, lock]:
        if info.files.to_list() != [package.directory] or info.archives.to_list() != [ctx.file.archive]:
            fail("Unexpected package closure")

    host = ctx.attr.host[MSBuildRuntimeInfo]
    identity = ctx.attr.host[MSBuildProductInfo]
    if host.product != identity or host.directory != layout.directory or host.environment != {"MODE": "test"} or host.entry_point != "Library.dll" or host.launch_mode != "dotnet":
        fail("Unexpected custom runtime")
    if host.version != "" or host.runtime_identifier != "" or identity.runtime_version != "" or identity.runtime_identifier != "" or identity.frameworks:
        fail("Expected unspecified runtime identity")
    if identity.sdk_version != None or identity.integrity != None or identity.source_revision != None or identity.signed != None or identity.ready_to_run != None:
        fail("Undeclared product claims")
    sdk = ctx.attr.sdk_host[MSBuildProductInfo]
    if not sdk.sdk_version or not sdk.integrity or not sdk.runtime_version or not sdk.runtime_identifier or "Microsoft.NETCore.App" not in sdk.frameworks:
        fail("Missing declared SDK identity")

    # Forward actual outputs through the downstream rule, including the individual
    # implementation selected from a graph with no complete workspace.
    return [DefaultInfo(files = depset(outputs + [ctx.file.assembly], transitive = [lock.files, binding.tool.files, host.files]))]

consumer = rule(
    implementation = _consumer,
    attrs = {
        "ordinary": attr.label(providers = [MSBuildGraphInfo]),
        "grouped": attr.label(providers = [MSBuildGraphInfo]),
        "split": attr.label(providers = [MSBuildGraphInfo]),
        "partial": attr.label(providers = [MSBuildGraphInfo]),
        "layout": attr.label(providers = [MSBuildLayoutInfo]),
        "static_layout": attr.label(providers = [MSBuildLayoutInfo]),
        "binding": attr.label(providers = [MSBuildBindingInfo]),
        "nuget": attr.label(providers = [MSBuildPackageInfo]),
        "lock": attr.label(providers = [MSBuildPackageLockInfo]),
        "host": attr.label(providers = [MSBuildRuntimeInfo, MSBuildProductInfo]),
        "sdk_host": attr.label(providers = [MSBuildProductInfo]),
        "config": attr.label(allow_single_file = True),
        "archive": attr.label(allow_single_file = True),
        "assembly": attr.label(allow_single_file = True),
    },
)
