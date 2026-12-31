"""Compose and inspect unpacked Windows Desktop trees using the registered SDK."""

load("//msbuild/testing:defs.bzl", "DOTNET_ISOLATED_ENV", "NATIVE_TOOLS", "bootstrap_project", "build_launcher")

_SDK = Label("//msbuild:toolchain_type")

def _packs(ctx):
    sdk = ctx.toolchains[_SDK]
    tool = ctx.actions.declare_directory(ctx.label.name + ".tool")
    name = ctx.file._project.basename.removesuffix(".csproj")
    bootstrap_project(
        ctx,
        sdk.dotnet,
        ctx.file._project,
        depset([ctx.file._project, ctx.file._props, ctx.file._source, ctx.file._metadata]),
        [tool],
        name + "Bootstrap",
        launcher = build_launcher(ctx),
        sdk_version = sdk.sdk_version,
        sdk_files = sdk.managed,
    )
    refs = ctx.actions.declare_directory(ctx.label.name + ".ref")
    runtime = ctx.actions.declare_directory(ctx.label.name + ".runtime")
    inputs = [ctx.file.references, ctx.file.runtime]
    outputs = [refs, runtime]
    args = [tool.path + "/" + name + ".dll", ctx.file.references.path, ctx.file.runtime.path, refs.path, runtime.path]
    groups = dict(references = depset([refs]), runtime = depset([runtime]))
    if hasattr(ctx.file, "_contract"):
        manifest = ctx.actions.declare_file(ctx.label.name + ".manifest.json")
        inputs.append(ctx.file._contract)
        outputs.append(manifest)
        args.extend([ctx.file._contract.path, manifest.path])
        groups["manifest"] = depset([manifest])
    else:
        args.extend(ctx.attr.reference_assemblies)
    ctx.actions.run(
        executable = sdk.dotnet,
        arguments = args,
        inputs = inputs,
        toolchain = _SDK,
        tools = depset([tool], transitive = [sdk.runtime]),
        env = DOTNET_ISOLATED_ENV,
        execution_requirements = {"block-network": "1"},
        outputs = outputs,
        mnemonic = name,
    )
    return [
        DefaultInfo(files = depset(outputs)),
        OutputGroupInfo(**groups),
    ]

def _file(name):
    return attr.label(default = Label("//tests/desktop/packs:" + name), allow_single_file = True)

def _rule(name):
    attrs = {
        "references": attr.label(mandatory = True, allow_single_file = True),
        "runtime": attr.label(mandatory = True, allow_single_file = True),
        "_metadata": _file("PackMetadata.cs.txt"),
        "_project": _file(name + ".csproj"),
        "_props": _file("Directory.Build.props"),
        "_source": _file(name + ".cs.txt"),
    }
    if name == "WpfPacks":
        attrs["_contract"] = _file("wpf.json")
    else:
        attrs["reference_assemblies"] = attr.string_list(mandatory = True)
    return rule(implementation = _packs, attrs = attrs, toolchains = [_SDK, NATIVE_TOOLS])

winforms_packs = _rule("WinFormsPacks")
wpf_packs = _rule("WpfPacks")

def wpf_pack_targets(name, graph):
    """Expose the WPF graph's targeting tree, runtime tree and owner receipt.

    Args:
        name: Prefix for the generated pack targets.
        graph: Label of the WPF graph containing all shipping and reference projects.
    """
    workspace = name + "_workspace"
    native.filegroup(name = workspace, srcs = [graph], output_group = "workspace")
    wpf_packs(name = name + "_packs", references = ":" + workspace, runtime = ":" + workspace)
    for suffix, group in [("reference_pack", "references"), ("runtime_pack", "runtime"), ("manifest", "manifest")]:
        native.filegroup(
            name = name + "_" + suffix,
            srcs = [":" + name + "_packs"],
            output_group = group,
            visibility = ["//visibility:public"],
        )
