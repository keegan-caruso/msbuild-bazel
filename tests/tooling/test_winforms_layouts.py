"""Separate layout contracts, direct tree bindings and checksum failure controls."""
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'graph_build'))
import winforms_layouts as layouts
import winforms_layout_verify as checker
import winforms_source as source


class WinFormsLayoutsTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix='forms-layouts-')
        self.addCleanup(self.temporary.cleanup)
        self.base = Path(self.temporary.name)
        self.products = self.base / 'products'
        self.products.mkdir()
        self.manifest = dict(schemaVersion=1, sourceCommit='b49a70610a82133a395227d80efce1ed2c296131', assemblies={}, resources=[])
        for name in source.REQUIRED:
            pair = {}
            for role in ['reference', 'runtime']:
                path = self.products / role / (name + '.dll')
                path.parent.mkdir(exist_ok=True)
                path.write_bytes((role + name).encode())
                pair[role] = dict(path=path.relative_to(self.products).as_posix(), sha256=source.digest(path))
            self.manifest['assemblies'][name] = pair
        path = self.products / 'de/System.Windows.Forms.resources.dll'
        path.parent.mkdir()
        path.write_bytes(b'german')
        self.manifest['resources'].append(dict(path=path.relative_to(self.products).as_posix(), sha256=source.digest(path),
                                              destination='de/System.Windows.Forms.resources.dll'))
        self.rules = self.base / 'rules'
        (self.rules / 'tests/graph_build').mkdir(parents=True)
        shutil.copyfile(source.ROOT / 'tests/graph_build/WinFormsConsumer.cs.txt', self.rules / 'tests/graph_build/WinFormsConsumer.cs.txt')
        self.workspace = self.base / 'workspace'
        self.contract = layouts.prepare(self.manifest, self.products, self.workspace, rules=self.rules, portable_macos=True)

    def request(self, role):
        folder = 'ref' if role == 'references' else 'runtime'
        return dict(manifest=str(self.workspace / 'expected-layouts.json'), role=role, entries=[
            dict(source=str(self.workspace / 'producer' / folder / name), path=name)
            for name in self.contract[role]])

    def output(self, role):
        request = self.request(role)
        root = self.base / (role + '-layout')
        root.mkdir()
        for item in request['entries']:
            path = root / item['path']
            path.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(item['source'], path)
        (root / '.verified.json').write_bytes(checker.verify(request).encode('utf-8'))
        return root

    def test_cli_marker_bytes_are_utf8_with_lf(self):
        request = self.request('references')
        request_file = self.base / 'request.json'
        request_file.write_text(json.dumps(request))
        output = self.base / 'marker.json'
        result = subprocess.run([sys.executable, str(Path(checker.__file__)), str(request_file), str(output)],
                                capture_output=True, text=True, timeout=30)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(checker.verify(request).encode('utf-8'), output.read_bytes())
        self.assertNotIn(b'\r\n', output.read_bytes())

    def test_consumer_uses_two_declared_trees_and_consistent_reference_alias(self):
        self.assertFalse((self.workspace / 'assets').exists())
        build = (self.workspace / 'BUILD.bazel').read_text()
        self.assertIn('":forms_references":"assets/ref"', build)
        self.assertIn('":forms_runtime":"assets/runtime"', build)
        self.assertNotIn('inputs={"producer/', build)
        project = ET.fromstring((self.workspace / 'Consumer.csproj').read_text())
        self.assertTrue(all(item.findtext('HintPath').startswith('assets/ref/') for item in project.iter('Reference')))
        self.assertEqual('false', project.findtext('.//EnableDefaultNoneItems'))
        self.assertIn('/assets/ref/', (self.workspace / 'Directory.Build.targets').read_text())
        self.assertNotIn('source/ref/', (self.workspace / 'Consumer.csproj').read_text())
        self.assertIn('Manual verified snapshot', (self.workspace / 'handoff.json').read_text())

    def test_exact_reference_and_runtime_outputs(self):
        refs, runtime = self.output('references'), self.output('runtime')
        self.assertEqual(dict(references=10, runtime=12), layouts.verify(self.contract, refs, runtime))
        for name, pair in self.manifest['assemblies'].items():
            self.assertEqual(pair['reference']['sha256'], source.digest(refs / (name + '.dll')))
            self.assertEqual(pair['runtime']['sha256'], source.digest(runtime / (name + '.dll')))

    def test_corrupt_input_rejected_by_guard(self):
        request = self.request('references')
        Path(request['entries'][0]['source']).write_bytes(b'corrupt')
        with self.assertRaisesRegex(ValueError, 'Layout digest mismatch: references'):
            checker.verify(request)

    def test_missing_input_rejected_by_guard(self):
        request = self.request('runtime')
        Path(request['entries'][0]['source']).unlink()
        with self.assertRaisesRegex(ValueError, 'Missing layout member'):
            checker.verify(request)

    def test_inventory_and_destination_collisions_rejected(self):
        request = self.request('references')
        request['entries'].append(dict(request['entries'][0]))
        with self.assertRaisesRegex(ValueError, 'Duplicate layout destination'):
            checker.verify(request)
        request['entries'] = request['entries'][:-2]
        with self.assertRaisesRegex(ValueError, 'inventory differs'):
            checker.verify(request)

    def test_missing_corrupt_and_extra_output_rejected(self):
        refs, runtime = self.output('references'), self.output('runtime')
        path = refs / 'System.Windows.Forms.dll'
        original = path.read_bytes()
        path.unlink()
        with self.assertRaisesRegex(ValueError, 'inventory mismatch'):
            layouts.verify(self.contract, refs, runtime)
        path.write_bytes(b'changed')
        with self.assertRaisesRegex(ValueError, 'digest mismatch'):
            layouts.verify(self.contract, refs, runtime)
        path.write_bytes(original)
        (runtime / 'unexpected.dll').write_bytes(b'extra')
        with self.assertRaisesRegex(ValueError, 'inventory mismatch'):
            layouts.verify(self.contract, refs, runtime)

    def test_marker_is_part_of_the_exact_contract(self):
        refs, runtime = self.output('references'), self.output('runtime')
        (refs / '.verified.json').write_text('{}', encoding='utf-8')
        with self.assertRaisesRegex(ValueError, 'digest mismatch'):
            layouts.verify(self.contract, refs, runtime)

    def test_pins_are_read_from_rules_checkout_when_present(self):
        (self.rules / 'global.json').write_text('{"sdk":{"version":"11.0.200"}}\n', encoding='utf-8')
        (self.rules / 'MODULE.bazel').write_text(
            'bazel_dep(name = "rules_python", version = "1.8.0", dev_dependency = True)\n'
            'python.toolchain(python_version = "3.15")\n', encoding='utf-8')
        ws = self.base / 'pinned-workspace'
        layouts.prepare(self.manifest, self.products, ws, rules=self.rules, portable_macos=True)
        self.assertEqual('11.0.200', json.loads((ws / 'global.json').read_text(encoding='utf-8'))['sdk']['version'])
        module = (ws / 'MODULE.bazel').read_text(encoding='utf-8')
        self.assertIn('version="1.8.0"', module)
        self.assertIn('python_version="3.15"', module)


if __name__ == '__main__':
    unittest.main()
