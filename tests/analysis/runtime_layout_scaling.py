"""Check the real Bazel parameter files for overlapping workspace selections."""
import json
from pathlib import Path
import sys
import unittest


class WorkspaceSelectionTests(unittest.TestCase):
    def check_layout(self, manifest, projects, directories):
        rows = [json.loads(line) for line in manifest.read_text().splitlines()]
        root = rows[int(directories)]['source'].split('/workspace/')[0] + '/workspace/'
        expected = []
        for index in [*range(projects), 'nested']:
            nested = index == 'nested'
            output = '.' if index == 0 else f'out/{index}'
            if directories:
                expected.append(dict(source='', path=output, directory=True))
            target = '' if index == 0 else output + '/'
            folder = root + ('p0/nested/' if nested else f'p{index}/')
            assembly = 'Nested.dll' if nested else f'A{index}.dll'
            expected.append(dict(source=folder + assembly, path=target + assembly))
            for j in range(10):
                child = ('' if nested else 'nested/') + f'f{j}.dat'
                expected.append(dict(source=folder + child, path=target + child))
        self.assertEqual(len(rows), len(expected))
        for row, result in zip(rows, expected):
            self.assertEqual(row, result)

    def test_runtime_layout_order(self):
        self.check_layout(large, 1000, False)

    def test_combined_directories_and_root_destination(self):
        self.check_layout(combined, 50, True)


if __name__ == '__main__':
    combined, large = map(Path, sys.argv[1:])
    unittest.main(argv=sys.argv[:1])
