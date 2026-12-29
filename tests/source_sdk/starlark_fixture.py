"""Small File and Args model for Python-compatible SDK action fixtures."""
import ast
from pathlib import Path
from types import SimpleNamespace


class File(SimpleNamespace):
    def __init__(self, path, *, directory=False):
        path = Path(path)
        super().__init__(path=str(path), dirname=str(path.parent),
                         basename=path.name, is_directory=directory)


def _path(value):
    return value.path if hasattr(value, 'path') else str(value)


class Args:
    def __init__(self):
        self.values = []

    def add(self, value):
        self.values.append(_path(value))

    def add_all(self, values, *, expand_directories=True):
        if hasattr(values, 'to_list'):
            values = values.to_list()
        for value in values:
            if expand_directories and getattr(value, 'is_directory', False):
                raise ValueError('Fixture does not expand directory artifacts')
            self.add(value)

    def add_joined(self, values, *, join_with, omit_if_empty=True):
        values = list(values)
        if values or not omit_if_empty:
            self.add(join_with.join(_path(value) for value in values))


def capture(calls, **action):
    """Expose the argv that Bazel supplies after expanding Args objects."""
    action['arguments'] = [argument
                           for item in action.get('arguments', [])
                           for argument in (item.values if isinstance(item, Args) else [_path(item)])]
    calls.append(action)


def load_function(path, name, namespace):
    """Execute only the requested Python-compatible Starlark function body."""
    node = next(node for node in ast.parse(Path(path).read_text()).body
                if isinstance(node, ast.FunctionDef) and node.name == name)
    exec(compile(ast.Module(body=[node], type_ignores=[]), str(path), 'exec'), namespace)
    return namespace[name]
