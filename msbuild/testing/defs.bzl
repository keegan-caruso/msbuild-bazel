"""Test-only entry points for runner and qualification controls in fixture workspaces."""

load("//msbuild:graph.bzl", _graph = "graph_for_testing")
load("//msbuild:sync.bzl", _contract = "contract_for_testing", _sync = "sync_for_testing")

msbuild_contract = _contract
msbuild_graph = _graph
msbuild_sync = _sync
