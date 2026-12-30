"""Record target attributes from the Python-compatible Starlark used by qualification."""
import ast
import json
from pathlib import Path
import sys
from types import SimpleNamespace


def record(workspace):
    targets = {}

    def rule(name):
        def capture(**attributes):
            target = attributes.pop('name')
            targets[target] = dict(rule=name, **attributes)
        return capture

    names = ['py_binary', 'sdk_layout', 'sdk_zstd', 'sdk_runtime', 'stripped_runtime',
             'msbuild_sdk', 'msbuild_graph_runner', 'msbuild_graph', 'msbuild_graph_test']
    scope = {name: rule(name) for name in names}
    scope['native'] = SimpleNamespace(alias=rule('alias'), filegroup=rule('filegroup'))
    scope['load'] = lambda *args: None
    ast.parse((workspace / 'MODULE.bazel').read_text(), filename='MODULE.bazel')
    for name in ['sdk_declarations.bzl', 'BUILD.bazel']:
        exec(compile((workspace / name).read_text(), name, 'exec'), scope)
    return targets


if __name__ == '__main__':
    print(json.dumps(record(Path(sys.argv[1]))))
