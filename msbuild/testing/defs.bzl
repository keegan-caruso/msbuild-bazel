"""Graph runner controls and SDK fixtures for tests."""

load("//msbuild:graph.bzl", _graph = "graph_for_testing")
load("//msbuild/private:sdk_components.bzl", "sdk_components_target")
load("//msbuild/private:sdk_layout_files.bzl", "sdk_file_layout", _sdk_files = "sdk_files")

msbuild_graph = _graph
sdk_files = _sdk_files

def sdk_fixture(name, dotnet, srcs):
    """Expose a synthetic SDK layout and its classified compiler inputs.

    Args:
        name: Name of the layout. Compiler inputs use the _components suffix.
        dotnet: Fake executable.
        srcs: Files rooted beside the executable.
    """
    sdk_file_layout(name = name, dotnet = dotnet, srcs = srcs, tags = ["manual"])
    sdk_components_target(name = name + "_components", sdk = ":" + name, sdk_version = "11.0.101", tags = ["manual"])
