"""Compose the ASP.NET Core and CoreCLR products for framework-dependent apps."""

load("//msbuild:defs.bzl", "msbuild_graph", "msbuild_graph_runner", "msbuild_runtime_layout")

def aspnet_framework(name, core, inputs, outputs, provenance):
    """Build the shared framework and combine it with the CoreCLR layout.

    Args:
        name: Combined layout target.
        core: Matching standalone CoreCLR repository.
        inputs: Declared source and tool closure.
        outputs: Configured shared framework projects.
        provenance: Source pins.
    """
    constraints = [Label("@platforms//os:linux"), Label("@platforms//cpu:aarch64")]
    core = "@" + core + "//:"
    msbuild_graph_runner(name = "runner", tags = ["manual"])
    msbuild_graph(
        name = "graph",
        runner = ":runner",
        contract = "graph.json",
        srcs = inputs,
        input_paths = {core + "Microsoft.NETCore.App.Ref": "packs/Microsoft.NETCore.App.Ref"},
        project_outputs = outputs,
        linux_stable_paths = True,
        exec_compatible_with = constraints,
        target_compatible_with = constraints,
    )
    msbuild_runtime_layout(
        name = name,
        base_layout = core + "product_layout",
        graph = ":graph",
        projects = sorted(outputs.keys()),
        framework_name = "Microsoft.AspNetCore.App",
        version = "11.0.0",
        target_framework = "net11.0",
        target_framework_moniker = ".NETCoreApp,Version=v11.0",
        runtime_identifier = "linux-arm64",
        build_id = provenance["sourceCommit"],
        build_info = "source-aspnetcore.json",
        provenance = json.encode(dict(provenance, signed = False, readyToRun = False)),
        data = {
            "upstream/LICENSE.txt": "aspnetcore/LICENSE.txt",
            "upstream/THIRD-PARTY-NOTICES.txt": "aspnetcore/THIRD-PARTY-NOTICES.txt",
            "upstream/src/submodules/MessagePack-CSharp/LICENSE": "aspnetcore/MessagePack-CSharp/LICENSE",
        },
        target_compatible_with = constraints,
    )
