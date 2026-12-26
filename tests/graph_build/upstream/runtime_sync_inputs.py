"""Authored workspace snapshot for the managed runtime/JIT sync fixtures.

Compilation products are bound separately. Keep locks and implicit MSBuild inputs;
exclude Bazel control files and fixture reports so publication cannot key itself.
"""
from pathlib import Path
import sys

_GRAPH_BUILD = str(Path(__file__).resolve().parents[1])
if _GRAPH_BUILD not in sys.path:
    sys.path.insert(0, _GRAPH_BUILD)

from fixture_host import iter_execution_log

SYNC_SRCS = 'srcs=glob(["**"],exclude=' + repr([
    'BUILD.bazel', 'MODULE.bazel', 'MODULE.bazel.lock', 'graph.generated.json', 'graph.generated.bzl',
    '.git/**', '.tools/**', '.cache/**', '.nuget/**', '.package-source/**', '.cli/**',
    'bazel-*/**', '**/bin/**', '**/obj/**', 'artifacts/**',
    'jit-public.json', 'source-products.tar.gz',
]) + ',allow_empty=False)'

action_records = iter_execution_log


def assert_preparation_reused(path):
    assert not any(row.get('mnemonic') == 'MSBuildSyncPrepare' for row in action_records(path)), 'Unchanged sync/check repeated qualification'
