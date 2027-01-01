"""Test-only entry points for runner and qualification controls in fixture workspaces."""

load("//msbuild:graph.bzl", _graph = "graph_for_testing")
load("//msbuild:sync.bzl", _contract = "msbuild_contract", _sync = "msbuild_sync")
load("//msbuild/private:sdk_components.bzl", "sdk_components_target")
load("//msbuild/private:sdk_layout_files.bzl", "sdk_file_layout")

msbuild_graph = _graph

def msbuild_contract(name, qualification = None, **kwargs):
    """Exercise the requested qualification in repository fixtures."""
    _contract(name = name, qualification_mode = "full" if qualification == "auto" else qualification or "auto", **kwargs)

def msbuild_sync(name, qualification = None, **kwargs):
    """Exercise the requested qualification in repository fixtures."""
    _sync(name = name, qualification_mode = "full" if qualification == "auto" else qualification or "auto", **kwargs)

def sdk_fixture(name, dotnet, srcs):
    """Expose a synthetic SDK layout and its classified compiler inputs.

    Args:
        name: Name of the layout. Compiler inputs use the _components suffix.
        dotnet: Fake executable.
        srcs: Files rooted beside the executable.
    """
    sdk_file_layout(name = name, dotnet = dotnet, srcs = srcs, tags = ["manual"])
    sdk_components_target(name = name + "_components", sdk = ":" + name, sdk_version = "11.0.101", tags = ["manual"])
