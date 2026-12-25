"""Check evidence from the Windows-only WPF consumer with portable controls."""
import copy
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'graph_build'))
import desktop_edits as edits
import wpf_consumer as probe
import wpf_edits


class WpfConsumerTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.manifest = {}
        for name in probe.REFERENCES:
            self.manifest[probe.REF + name + '.dll'] = dict(sha256='a' * 64)
            self.manifest[probe.LIB + name + '.dll'] = dict(sha256='b' * 64)
        self.manifest[probe.LIB + 'DirectWriteForwarder.dll'] = dict(sha256='d' * 64)
        self.manifest[probe.NATIVE + 'wpfgfx_cor3.dll'] = dict(sha256='c' * 64)

    def test_full_producer_lock_requires_exact_support_versions(self):
        names = (*probe.SUPPORT, 'Microsoft.Private.Winforms')
        packages = [dict(id=name.lower(), version=probe.SUPPORT_VERSION) for name in names]
        probe.verify_support_packages(dict(packages=packages))
        reduced = [p for p in packages if p['id'] != 'system.formats.nrbf']
        for extra in [[], [dict(id='System.Formats.Nrbf', version='11.0.0')]]:
            with self.assertRaisesRegex(ValueError, 'full WPF producer lock.*System.Formats.Nrbf'):
                probe.verify_support_packages(dict(packages=reduced + extra))

    def test_require_compiler_path_and_digest_including_windowsbase(self):
        lines = [f'D:/w/WpfApp/assets/ref/ref/net11.0/{name}.dll|' + 'A' * 64 for name in probe.REFERENCES]
        probe.verify_references(lines, self.manifest)
        for wrong in [lines[1:], lines + [lines[0]], [lines[0].replace('assets/ref', 'sdk')] + lines[1:],
                      [lines[0].replace('A' * 64, 'B' * 64)] + lines[1:]]:
            with self.assertRaisesRegex(ValueError, 'compiler reference'):
                probe.verify_references(wrong, self.manifest)

    def test_require_actual_managed_native_and_render_receipts(self):
        loaded = {Path(name).name: dict(path=str(self.root / Path(name).name), sha256=data['sha256'])
                  for name, data in self.manifest.items() if name.startswith(probe.RUNTIME)}
        record = dict(directory=str(self.root), loaded=loaded,
                      controls=dict(apartment='STA', mode='SoftwareOnly', label='compiled-xaml-v1',
                                    text='desktop-v1:2', pixel='A06020FF'))

        def check(value):
            return probe.verify_launch('WPF-RECEIPT:' + json.dumps(value), self.manifest)

        self.assertEqual(record, check(record))
        for field in record['controls']:
            changed = copy.deepcopy(record)
            changed['controls'][field] = 'wrong'
            with self.assertRaisesRegex(ValueError, 'rendered'):
                check(changed)
        for name in ('WindowsBase.dll', 'DirectWriteForwarder.dll', 'wpfgfx_cor3.dll'):
            for field in ('path', 'sha256'):
                changed = copy.deepcopy(record)
                changed['loaded'][name][field] = 'wrong'
                with self.assertRaisesRegex(ValueError, 'load'):
                    check(changed)
            changed = copy.deepcopy(record)
            del changed['loaded'][name]
            with self.assertRaisesRegex(ValueError, 'Missing WPF'):
                check(changed)

    def test_unreferenced_implementation_needs_one_app_local_host_binding(self):
        target = {'selected': {'runtime': {'DirectWriteForwarder.dll': {}}}}
        deps = dict(runtimeTarget={'name': 'app'}, targets={'app': target},
                    libraries={'selected': {'type': 'reference'}, 'other': {'type': 'reference'}})
        names = ['DirectWriteForwarder']
        probe.verify_host_bindings(deps, names)
        for group, path in [('runtime', 'DirectWriteForwarder.dll'),
                            ('runtimeTargets', 'runtimes/win/lib/net11.0/DirectWriteForwarder.dll')]:
            target['other'] = {group: {path: {}}}
            with self.assertRaisesRegex(ValueError, 'single app-local'):
                probe.verify_host_bindings(deps, names)
        del target['other']
        deps['libraries']['selected']['type'] = 'package'
        with self.assertRaisesRegex(ValueError, 'single app-local'):
            probe.verify_host_bindings(deps, names)
        target.clear()
        with self.assertRaisesRegex(ValueError, 'Missing app-local'):
            probe.verify_host_bindings(deps, names)
    def test_combined_rejects_transitive_package_fallback(self):
        target = {'selected': {'runtime': {'System.Windows.Extensions.dll': {}}}}
        deps = dict(runtimeTarget={'name': 'app'}, targets={'app': target},
                    libraries={'selected': {'type': 'reference'}, 'other': {'type': 'package'}})
        names = ['System.Windows.Extensions']
        probe.verify_host_bindings(deps, names)
        for group in ('runtime', 'runtimeTargets'):
            target['other'] = {group: {'runtimes/win/lib/net11.0/System.Windows.Extensions.dll': {}}}
            with self.assertRaisesRegex(ValueError, 'single app-local'):
                probe.verify_host_bindings(deps, names)
        target.clear()
        with self.assertRaisesRegex(ValueError, 'Missing app-local'):
            probe.verify_host_bindings(deps, names)

    def test_combined_uses_the_same_directory_and_host(self):
        receipt = {'dotnet': str(self.root / 'dotnet.exe'), 'directory': str(self.root)}
        with patch.object(probe, 'verify_launch', return_value=dict(receipt)), \
                patch.object(probe.winforms_source, 'check_launch', return_value=receipt):
            self.assertEqual(receipt, probe.check_app('output', self.manifest, {'forms': True})['forms'])
            for key in receipt:
                with self.subTest(key=key):
                    original = receipt[key]
                    receipt[key] += '.other'
                    with self.assertRaisesRegex(ValueError, 'same app'):
                        probe.check_app('output', self.manifest, {'forms': True})
                    receipt[key] = original

    def test_combined_requires_two_independent_controls(self):
        products = self.root / 'direct'
        products.mkdir()
        files = {'PresentationFramework.dll': 'Missing WPF product: PresentationFramework.dll',
                 'System.Windows.Forms.dll': 'Missing source runtime product: System.Windows.Forms'}
        for name in files:
            (products / name).write_text('product')
        positive, negative = [], {}

        def command(name, args, *, cwd, env, success=True):
            present = {item.name for item in cwd.iterdir()}
            if success:
                self.assertEqual(set(files), present)
                positive.append(cwd)
                return str(cwd)
            self.assertIn(cwd, positive)
            removed, = set(files) - present
            negative[cwd] = removed
            return files[removed]

        with patch.object(probe, 'verify_products'), patch.object(probe.winforms_source, 'verify_output'), \
                patch.object(probe, 'bazel_environment', return_value={}), \
                patch.object(probe, 'check_app', side_effect=lambda text, *_: {'directory': text}):
            probe.verify_copy(command, products, self.root / 'copy', {'dotnet': 'dotnet.exe'},
                              self.manifest, {'forms': True})
        self.assertEqual(2, len(set(positive)))
        self.assertEqual(set(files), set(negative.values()))
        self.assertEqual(set(files), {item.name for item in products.iterdir()})

    def test_validate_staged_runtime_inventory(self):
        items = {}
        for count, prefix, subdir in [(23, probe.REF, ''), (29, probe.LIB, ''), (169, probe.LIB, 'de/'),
                                      (6, probe.NATIVE, 'native-')]:
            for i in range(count):
                name = subdir + str(i) + '.dll'
                product = self.root / name
                product.parent.mkdir(parents=True, exist_ok=True)
                product.write_bytes(name.encode())
                items[prefix + name] = dict(sha256=probe.digest(product))
        probe.verify_products(self.root, items)
        (self.root / 'de/0.dll').write_bytes(b'changed')
        with self.assertRaisesRegex(ValueError, 'staged'):
            probe.verify_products(self.root, items)
        del items[probe.LIB + 'de/0.dll']
        with self.assertRaisesRegex(ValueError, 'Incomplete'):
            probe.verify_products(self.root, items)

    def test_edit_behavior_and_reverts(self):
        loaded = {Path(name).name: dict(path=str(self.root / Path(name).name), sha256=data['sha256'])
                  for name, data in self.manifest.items() if name.startswith(probe.RUNTIME)}
        baseline = dict(apartment='STA', mode='SoftwareOnly', label='compiled-xaml-v1',
                        text='desktop-v1:2', pixel='A06020FF', peer='Button')

        def launch(phase, controls):
            line = json.dumps(dict(directory=str(self.root), loaded=loaded, controls=controls))
            return wpf_edits.inspect_launch(phase, 'WPF-RECEIPT:' + line, self.manifest)

        for phase, change in [('xaml', dict(pixel='802040FF')), ('shared', dict(text='desktop-v2:2')),
                              ('framework', dict(peer='EditedButton'))]:
            edited = dict(baseline, **change)
            self.assertEqual(edited, launch(phase, edited))
            self.assertEqual(baseline, launch(phase + '-revert', baseline))
            with self.assertRaisesRegex(ValueError, 'rendered'):
                launch(phase, baseline)
            with self.assertRaisesRegex(ValueError, 'rendered'):
                launch('recovery', edited)

    def test_xaml_requires_fresh_baml_app_and_only_app_graph(self):
        app = dict(mnemonic='MSBuildGraph', targetLabel='//:graph')
        framework = dict(app, targetLabel='@@wpf_graph+//:graph')
        base = dict(app='app', baml='baml', logic='logic', wpf='wpf')
        both = edits.summarize([framework, app])
        edits.check_phase('framework', both, dict(base, wpf='new'), base)
        changed = dict(base, baml='new', app='new')
        edits.check_phase('xaml', edits.summarize([app]), changed, base)
        for bad in [dict(base, app='new'), dict(base, baml='new'), dict(changed, wpf='wrong')]:
            with self.assertRaises(ValueError):
                edits.check_phase('xaml', edits.summarize([app]), bad, base)
        with self.assertRaisesRegex(ValueError, 'consumer graph'):
            edits.check_phase('xaml', both, changed, base)

    def test_edits_require_passing_controls_and_cold_graph_records(self):
        receipts = [dict(name=name, exitCode=0) for name in ('sync', 'build', 'sync-check', 'app', 'copied-app')]
        receipt = self.root / 'receipts.json'
        receipt.write_text(json.dumps(receipts))
        with self.assertRaisesRegex(ValueError, 'missing-product'):
            wpf_edits.check_seed(self.root)
        receipt.write_text(json.dumps(receipts + [dict(name='missing-product', exitCode=1)]))
        for name, label in [('sync', '@@wpf_graph+//:graph'), ('build', '//:graph')]:
            action = dict(mnemonic='MSBuildGraph', targetLabel=label)
            (self.root / (name + '.execution.json')).write_text(json.dumps(action))
        wpf_edits.check_seed(self.root)
        (self.root / 'build.execution.json').write_text(json.dumps(dict(action, cacheHit=True)))
        with self.assertRaisesRegex(ValueError, 'uncached'):
            wpf_edits.check_seed(self.root)
