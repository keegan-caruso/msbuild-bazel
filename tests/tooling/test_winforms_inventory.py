"""Inventory selections never infer product roles from basename or CSV order."""
import copy
import csv
import io
from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'graph_build'))
import winforms_inventory as inventory


class WinFormsInventoryTests(unittest.TestCase):
    def setUp(self):
        self.rows = []
        self.selection = dict(references={}, dependencies={})
        for name, owner in sorted(inventory.OWNERS.items()):
            self.add('artifacts/bin/' + owner + '/Release/net11.0/' + name + '.dll', 'a')
            self.add('artifacts/bin/Tests/Release/net11.0-windows7.0/' + name + '.dll', 'a')
        for name in sorted(inventory.DEPENDENCIES):
            generic = 'artifacts/bin/App/Release/net11.0/' + name + '.dll'
            runtime = 'artifacts/bin/App/Release/net11.0/runtimes/win/lib/net11.0/' + name + '.dll'
            self.add(generic, 'b')
            self.add(runtime, 'c')
            self.selection['dependencies'][name] = dict(reference=generic, runtime=runtime)
        self.add('artifacts/bin/System.Windows.Forms/Release/net11.0/de/System.Windows.Forms.resources.dll', 'd')
        self.add('artifacts/bin/Tests/Release/net11.0-windows7.0/de/System.Windows.Forms.resources.dll', 'd')

    def add(self, path, character):
        self.rows.append(dict(Algorithm='SHA256', Hash=character.upper() * 64, Path='D:\\d11\\src\\' + path.replace('/', chr(92))))

    def parse(self, rows=None):
        output = io.StringIO()
        writer = csv.DictWriter(output, fieldnames=['Algorithm', 'Hash', 'Path'])
        writer.writeheader()
        writer.writerows(self.rows if rows is None else rows)
        return inventory.inventory(output.getvalue(), 'D:/d11/src')

    def derive(self, selection=None, rows=None, fallback=True):
        return inventory.derive(self.parse(rows), selection or self.selection, fallback)

    def test_deterministic_selection_uses_owned_outputs_and_exact_dependency_roles(self):
        manifest, report = self.derive()
        reverse, reverse_report = self.derive(rows=list(reversed(self.rows)))
        self.assertEqual(manifest, reverse)
        self.assertEqual(report, reverse_report)
        source = manifest['assemblies']['System.Windows.Forms']
        self.assertEqual('artifacts/bin/System.Windows.Forms/Release/net11.0/System.Windows.Forms.dll', source['runtime']['path'])
        dependency = manifest['assemblies']['Microsoft.Win32.SystemEvents']
        self.assertEqual('b' * 64, dependency['reference']['sha256'])
        self.assertEqual('c' * 64, dependency['runtime']['sha256'])
        self.assertEqual(1, len(manifest['resources']))
        self.assertEqual('de/System.Windows.Forms.resources.dll', manifest['resources'][0]['destination'])
        origins = {entry['name']: entry for entry in report['assemblies']}
        self.assertEqual('implementation-fallback', origins['System.Windows.Forms']['referenceOrigin'])
        self.assertEqual('explicit-dependency-copy', origins['Microsoft.Win32.SystemEvents']['runtimeOrigin'])
        self.assertEqual('inventory-only', report['evidenceKind'])

    def test_reference_fallback_requires_explicit_opt_in(self):
        with self.assertRaisesRegex(ValueError, 'explicitly allow implementation references'):
            self.derive(fallback=False)
        selection = copy.deepcopy(self.selection)
        for name, owner in inventory.OWNERS.items():
            path = 'artifacts/obj/' + owner + '/Release/net11.0/ref/' + name + '.dll'
            self.add(path, 'e')
            selection['references'][name] = path
        manifest, report = self.derive(selection=selection, fallback=False)
        self.assertEqual('e' * 64, manifest['assemblies']['System.Drawing']['reference']['sha256'])
        self.assertTrue(all(entry['referenceOrigin'] == 'explicit-inventory-selection' for entry in report['assemblies']))

    def test_separate_reference_is_not_mistaken_for_contradictory_runtime(self):
        name = 'System.Windows.Forms'
        self.add('artifacts/bin/' + name + '/Release/net11.0/ref/' + name + '.dll', 'e')
        self.derive()

    def test_missing_owner_is_not_replaced_by_identical_test_copy(self):
        rows = [row for row in self.rows if '\\System.Windows.Forms\\Release\\net11.0\\System.Windows.Forms.dll' not in row['Path']]
        with self.assertRaisesRegex(ValueError, 'Missing selected inventory product.*System.Windows.Forms/Release'):
            self.derive(rows=rows)

    def test_contradictory_source_copies_fail_instead_of_choosing_one(self):
        self.add('artifacts/bin/Other/Release/net11.0/System.Windows.Forms.dll', 'f')
        with self.assertRaisesRegex(ValueError, 'Contradictory net11 source product copies: System.Windows.Forms'):
            self.derive()

    def test_contradictory_source_copy_matching_is_case_insensitive(self):
        self.add('ARTIFACTS/BIN/Other/RELEASE/NET11.0/SYSTEM.WINDOWS.FORMS.DLL', 'f')
        with self.assertRaisesRegex(ValueError, 'Contradictory net11 source product copies'):
            self.derive()

    def test_other_frameworks_do_not_conflict_with_net11_source(self):
        self.add('artifacts/bin/System.Drawing.Common/Release/net10.0/System.Drawing.Common.dll', 'f')
        self.derive()

    def test_explicit_missing_reference_never_silently_falls_back(self):
        self.selection['references']['System.Windows.Forms'] = 'missing/System.Windows.Forms.dll'
        with self.assertRaisesRegex(ValueError, 'Missing selected inventory product: missing'):
            self.derive()

    def test_missing_dependency_selection_and_product_report_exact_names(self):
        selection = copy.deepcopy(self.selection)
        del selection['dependencies']['Microsoft.Win32.SystemEvents']
        with self.assertRaisesRegex(ValueError, 'Missing direct runtime dependency selections: Microsoft.Win32.SystemEvents'):
            self.derive(selection=selection)
        self.selection['dependencies']['Microsoft.Win32.SystemEvents']['runtime'] = 'missing/Microsoft.Win32.SystemEvents.dll'
        with self.assertRaisesRegex(ValueError, 'Missing selected inventory product: missing/Microsoft.Win32.SystemEvents.dll'):
            self.derive()

    def test_duplicate_paths_rejected_even_with_matching_hashes(self):
        self.rows.append(dict(self.rows[0]))
        with self.assertRaisesRegex(ValueError, 'Duplicate or case-colliding'):
            self.parse()

    def test_case_colliding_paths_rejected_even_with_different_hashes(self):
        duplicate = dict(self.rows[0], Path=self.rows[0]['Path'].lower(), Hash='f' * 64)
        self.rows.append(duplicate)
        with self.assertRaisesRegex(ValueError, 'Duplicate or case-colliding'):
            self.parse()

    def test_root_escape_and_invalid_digest_rejected(self):
        for path in ['D:/other/file.dll', 'D:/d11/src/../outside.dll', 'D:/d11/src/ref//file.dll']:
            with self.subTest(path=path):
                rows = [dict(self.rows[0], Path=path)]
                with self.assertRaises(ValueError):
                    self.parse(rows)
        with self.assertRaisesRegex(ValueError, 'Expected SHA256'):
            self.parse([dict(self.rows[0], Hash='not-a-hash')])


    def test_contradictory_source_satellite_copies_rejected(self):
        self.add('artifacts/bin/Other/Release/net11.0/de/System.Windows.Forms.resources.dll', 'f')
        with self.assertRaisesRegex(ValueError, 'Contradictory net11 source satellite copies'):
            self.derive()

    def test_case_colliding_selection_names_rejected(self):
        name = 'microsoft.win32.systemevents'
        self.selection['dependencies'][name] = dict(reference=None, runtime='unused.dll')
        with self.assertRaisesRegex(ValueError, 'Case-colliding selected assembly names'):
            self.derive()

    def test_source_override_and_wrong_dependency_filename_rejected(self):
        self.selection['dependencies']['System.Windows.Forms'] = dict(reference=None, runtime='unused.dll')
        with self.assertRaisesRegex(ValueError, 'cannot replace'):
            self.derive()
        del self.selection['dependencies']['System.Windows.Forms']
        self.selection['dependencies']['Microsoft.Win32.SystemEvents']['runtime'] = 'wrong.dll'
        with self.assertRaisesRegex(ValueError, 'filename must match'):
            self.derive()


if __name__ == '__main__':
    unittest.main()
