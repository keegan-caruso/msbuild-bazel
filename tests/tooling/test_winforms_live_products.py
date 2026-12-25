"""Reproduce the live-source recipe without unpinned archives or reference fallback."""
import hashlib
import json
from pathlib import Path
import sys
import tempfile
import unittest
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'graph_build'))
import winforms_live_products as live


class WinFormsLiveProductsTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix='live-forms-')
        self.addCleanup(self.temporary.cleanup)
        self.base = Path(self.temporary.name)
        self.graph = self.base / 'graph'
        self.archives = self.base / 'external'
        self.recipe = json.loads(live.RECIPE.read_text())
        owners = dict(live.OWNERS, **{'System.Windows.Forms.Design': 'System.Windows.Forms.Design'})
        for name, owner in owners.items():
            runtime = self.graph / ('artifacts/bin/' + owner + '/Release/net11.0/' + name + '.dll')
            runtime.parent.mkdir(parents=True, exist_ok=True)
            runtime.write_bytes(('runtime:' + name).encode())
            reference = self.recipe['sourceReferences'][name]
            if reference:
                file = self.graph / reference
                file.parent.mkdir(parents=True, exist_ok=True)
                file.write_bytes(('reference:' + name).encode())
        rows = []
        for name, item in self.recipe['packages'].items():
            archive = self.archives / name / 'file' / (name.lower() + '.' + item['version'] + '.nupkg')
            archive.parent.mkdir(parents=True)
            members = set([item['reference'], item['runtime']] + self.recipe['runtimeOnlyAssemblies'].get(name, []))
            with zipfile.ZipFile(archive, 'w') as package:
                for member in sorted(members):
                    package.writestr(member, member.encode())
            rows.append(dict(id=name, version=item['version'], sha256=hashlib.sha256(archive.read_bytes()).hexdigest()))
        self.lock = self.base / 'nuget.lock.json'
        self.lock.write_text(json.dumps(dict(packages=rows)))
        self.output = self.base / 'products'

    def build(self):
        return live.materialize(self.graph, self.lock, self.archives, self.output, self.recipe)

    def test_complete_recipe_verifies_source_roles_packages_and_messages(self):
        manifest, provenance = self.build()
        self.assertEqual(19, len(manifest['assemblies']))
        self.assertEqual(['Accessibility', 'Microsoft.VisualBasic', 'System.Drawing'], provenance['sourceReferenceFallback'])
        self.assertEqual(['System.Diagnostics.EventLog.Messages'], provenance['runtimeOnlyReferenceFallback'])
        message = manifest['assemblies']['System.Diagnostics.EventLog.Messages']
        self.assertEqual(message['reference'], message['runtime'])
        name = 'System.Windows.Forms'
        self.assertNotEqual(manifest['assemblies'][name]['reference']['sha256'], manifest['assemblies'][name]['runtime']['sha256'])
        self.assertTrue((self.output / 'manifest.json').is_file())

    def test_missing_true_reference_does_not_use_runtime_as_fallback(self):
        (self.graph / self.recipe['sourceReferences']['System.Windows.Forms']).unlink()
        with self.assertRaises(FileNotFoundError):
            self.build()
        self.assertFalse((self.output / 'manifest.json').exists())

    def test_modified_archive_rejected_before_consumption(self):
        archive = next(self.archives.glob('*/file/*.nupkg'))
        archive.write_bytes(archive.read_bytes() + b'changed')
        with self.assertRaisesRegex(ValueError, 'archive digest mismatch'):
            self.build()

    def test_duplicate_archive_is_not_selected_arbitrarily(self):
        archive = next(self.archives.glob('*/file/*.nupkg'))
        duplicate = self.archives / 'duplicate/file' / archive.name
        duplicate.parent.mkdir(parents=True)
        duplicate.write_bytes(archive.read_bytes())
        with self.assertRaisesRegex(ValueError, 'Expected one producer archive'):
            self.build()

    def test_runtime_only_duplicates_are_rejected(self):
        package = 'System.Diagnostics.EventLog'
        self.recipe['runtimeOnlyAssemblies'][package] *= 2
        with self.assertRaisesRegex(ValueError, 'Duplicate product destination'):
            self.build()


if __name__ == '__main__':
    unittest.main()
