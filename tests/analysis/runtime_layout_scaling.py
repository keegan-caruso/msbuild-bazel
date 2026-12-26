"""Exercise the actual Starlark workspace_selection_args expansion with synthetic tree artifacts."""
import json
from pathlib import Path
import sys
import textwrap
from types import SimpleNamespace
import unittest

_SOURCE = (Path(__file__).resolve().parents[2] / 'msbuild/private/graph_artifacts.bzl').read_text()
_BODY = _SOURCE.split('    def entries(file, expander):\n', 1)[1].split('\n    args =', 1)[0]
_CODE = 'def entries(file, expander):\n' + textwrap.indent(textwrap.dedent(_BODY), '    ')
_PROBE_LINE = next(i for i, line in enumerate(_CODE.splitlines(), 1) if 'if prefix in by_prefix:' in line)


def _compile_entries(selections, include_directories=False):
    # Starlark statements in this callback are valid Python as well.
    ns = {
        'json': SimpleNamespace(encode=json.dumps),
        'selections': selections,
        'include_directories': include_directories,
    }
    exec(compile(_CODE, 'graph_artifacts.bzl', 'exec'), ns)
    return ns['entries']


def _run(projects, files, include_directories=False, destination_for=None):
    if destination_for is None:
        destination_for = lambda _: 'shared/framework/1'
    selections = [(f'workspace/p{i}/', f'A{i}.dll', destination_for(i)) for i in range(projects)]
    selections.append(('workspace/p0/nested/', 'Nested.dll', destination_for('nested')))
    children = [f'workspace/p{i}/nested/f{j}.dat' for i in range(projects) for j in range(files)]
    entries = _compile_entries(selections, include_directories=include_directories)
    expanded = [SimpleNamespace(path='tree/' + path) for path in children]
    expander = SimpleNamespace(expand=lambda _: expanded)
    probes = 0

    def trace(frame, event, arg):
        nonlocal probes
        if frame.f_code is entries.__code__ and event == 'line' and frame.f_lineno == _PROBE_LINE:
            probes += 1
        return trace

    sys.settrace(trace)
    try:
        actual = [json.loads(x) for x in entries(SimpleNamespace(path='tree'), expander)]
    finally:
        sys.settrace(None)
    expected = []
    for prefix, assembly, destination in selections:
        if include_directories:
            expected.append({'source': '', 'path': destination, 'directory': True})
        target = '' if destination == '.' else destination + '/'
        required = prefix + assembly
        expected.append({'source': 'tree/' + required, 'path': target + assembly})
        expected.extend(
            {'source': 'tree/' + path, 'path': target + path[len(prefix):]}
            for path in children
            if path.startswith(prefix) and path != required
        )
    return actual, expected, probes, len(children), len(selections)


class WorkspaceSelectionScalingTests(unittest.TestCase):
    def test_runtime_layout_linear_scaling_and_order(self):
        small_actual, small_expected, small_probes, small_children, small_sel = _run(100, 10)
        self.assertEqual(small_actual, small_expected)
        large_actual, large_expected, large_probes, large_children, large_sel = _run(1000, 10)
        self.assertEqual(large_actual, large_expected)
        self.assertLessEqual(large_probes, small_probes * 10 + 10)
        self.assertLess(large_probes, large_children * large_sel // 100)

    def test_combined_layout_preserves_directory_entries_and_root_destination(self):
        actual, expected, probes, children, selections = _run(
            50,
            4,
            include_directories=True,
            destination_for=lambda i: '.' if i == 0 else f'out/{i}',
        )
        self.assertEqual(actual, expected)
        self.assertEqual(actual[0], {'source': '', 'path': '.', 'directory': True})
        self.assertEqual(actual[1], {'source': 'tree/workspace/p0/A0.dll', 'path': 'A0.dll'})
        self.assertLess(probes, children * selections // 10)


if __name__ == '__main__':
    unittest.main()
