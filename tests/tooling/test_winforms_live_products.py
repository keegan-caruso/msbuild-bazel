"""Reproduce the live-source recipe without unpinned archives or reference fallback."""
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch
import zipfile
import xml.etree.ElementTree as ET

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'graph_build'))
import winforms_compare as comparison
import desktop_suites as suites
import winforms_direct as direct
import desktop_edits as edits
from winforms_edits import check_behavior
import winforms_live_products as live
import winforms_suites as forms


class WinFormsEditTests(unittest.TestCase):
    def test_restores_even_on_failure_and_preserves_concurrent_edit(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / 'resource'
            path.write_bytes(b'original')
            with self.assertRaises(RuntimeError):
                with edits.edit(path, b'original', b'edited'):
                    self.assertEqual(b'edited', path.read_bytes())
                    raise RuntimeError()
            self.assertEqual(b'original', path.read_bytes())
            with self.assertRaisesRegex(ValueError, 'one edit'):
                with edits.edit(path, b'missing', b'edited'):
                    self.fail()
            with self.assertRaisesRegex(ValueError, 'concurrent'):
                with edits.edit(path, b'original', b'edited'):
                    path.write_bytes(b'other')
            self.assertEqual(b'other', path.read_bytes())

    def test_edit_behavior_checks_title_message_clicks_and_framework_change(self):
        receipt = 'EDIT-RECEIPT:title-v1|desktop-v1:2|Button, Text: Source Forms'
        check_behavior('recovery', receipt)
        for phase, before, after in [('resource', 'title-v1', 'title-v2'), ('shared', 'desktop-v1', 'desktop-v2'),
                                     ('framework', 'Text', 'Label')]:
            check_behavior(phase, receipt.replace(before, after))
            for wrong in [receipt, receipt.replace(before, after).replace(':2', ':0')]:
                with self.assertRaisesRegex(ValueError, 'behavior'):
                    check_behavior(phase, wrong)

    def test_require_graph_scope_and_output_hashes(self):
        app = dict(mnemonic='MSBuildGraph', targetLabel='//:graph')
        forms = dict(app, targetLabel='@@winforms_live+//:workspace')
        base = dict(logic='logic', app='app', forms='forms')
        edits.check_phase('warm', edits.summarize([]), base, base)
        edits.check_phase('resource', edits.summarize([app]), dict(base, app='new'), base)
        edits.check_phase('shared', edits.summarize([app]), dict(base, logic='new'), base)
        edits.check_phase('framework', edits.summarize([forms, app]), dict(base, forms='new'), base)
        hits = [dict(r, cacheHit=True) for r in [forms, app]]
        edits.check_phase('resource-revert', edits.summarize(hits[1:]), base, base)
        edits.check_phase('framework-revert', edits.summarize(hits), base, base)
        edits.check_phase('recovery', edits.summarize(hits), base, base)
        for phase, actions, hashes in [('shared', [app], base), ('resource', [app, forms], dict(base, app='new')),
                                       ('framework', [forms], dict(base, forms='new')), ('recovery', [forms, app], base),
                                       ('shared-revert', hits, base), ('framework-revert', hits[1:], base),
                                       ('recovery', hits, dict(base, app='wrong')), ('warm', hits, base)]:
            with self.assertRaises(ValueError, msg=phase):
                edits.check_phase(phase, edits.summarize(actions), hashes, base)
        with self.assertRaisesRegex(ValueError, 'Multiple'):
            edits.summarize([app, app])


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

    def direct_request(self):
        for name, owner in live.DESIGN_FACADES.items():
            directory = self.graph / 'artifacts/bin' / owner / 'Release/net11.0'
            directory.mkdir(parents=True)
            (directory / (name + '.dll')).write_bytes(name.encode())
        self.recipe['sourceReferences'].update(dict.fromkeys(live.DESIGN_FACADES))
        for folder in self.graph.glob('artifacts/bin/*/Release/net11.0'):
            dll = next(folder.glob('*.dll'))
            item = dict(runtime={dll.name: {}})
            if dll.name == 'System.Windows.Forms.dll':
                for pair in self.recipe['packages'].values():
                    item['runtime'][pair['reference']] = {}
                    if pair['reference'] != pair['runtime']:
                        item.setdefault('runtimeTargets', {})[pair['runtime']] = dict(assetType='runtime')
                for members in self.recipe['runtimeOnlyAssemblies'].values():
                    for path in members:
                        item['runtimeTargets'][path] = dict(assetType='runtime')
            dll.with_suffix('.deps.json').write_text(json.dumps(dict(targets={'net11.0': {dll.name: item}})))
        recipe = self.base / 'recipe.json'
        recipe.write_text(json.dumps(self.recipe))
        for owner in direct.LOCALIZED:
            for culture in direct.CULTURES:
                resource = self.graph / 'artifacts/bin' / owner / 'Release/net11.0' / culture / (owner + '.resources.dll')
                resource.parent.mkdir(exist_ok=True)
                resource.write_bytes((owner + culture).encode())
        return dict(workspace=self.graph, archives=list(self.archives.rglob('*.nupkg')), lock=self.lock,
                    root=self.output, manifest=self.base / 'manifest.json', contract=self.base / 'contract.json',
                    recipe=recipe)

    def test_declared_archives_only_and_exact_inventory(self):
        request = self.direct_request()
        unrelated = self.archives / 'unrelated/file' / request['archives'][0].name
        unrelated.parent.mkdir(parents=True)
        unrelated.write_bytes(b'undeclared duplicate')
        direct.select(request)
        contract = json.loads(request['contract'].read_text())
        self.assertEqual(22, len(contract['references']))
        self.assertEqual(75, len(contract['runtime']))
        manifest = json.loads(request['manifest'].read_text())
        direct.source.verify_output(self.output / 'runtime', manifest)
        for name, pair in manifest['assemblies'].items():
            self.assertEqual(pair['reference']['sha256'], contract['references'][name + '.dll'])

    def test_unreviewed_managed_and_native_dependencies_fail(self):
        request = self.direct_request()
        deps = next(self.graph.rglob('System.Windows.Forms.deps.json'))
        for role, details, error in [('native', {}, 'native dependency'),
                                     ('runtimeTargets', {'assetType': 'native'}, 'runtime asset type'),
                                     ('runtime', {}, 'Unmatched runtime dependencies')]:
            data = json.loads(deps.read_text())
            data['targets']['net11.0']['added'] = {role: {'extra.dll': details}}
            deps.write_text(json.dumps(data))
            with self.assertRaisesRegex(ValueError, error):
                direct.select(request)

    def test_facade_fallback_rejected_when_reference_exists(self):
        request = self.direct_request()
        path = self.graph / 'artifacts/obj/System.Design.Facade/Release/net11.0/ref/System.Design.dll'
        path.parent.mkdir(parents=True)
        path.write_bytes(b'reference')
        with self.assertRaisesRegex(ValueError, 'reference assembly selection'):
            direct.select(request)

    def test_pack_inventory_requires_exact_metadata_and_bytes(self):
        root = self.base / 'pack'
        directory = root / 'ref/net11.0'
        directory.mkdir(parents=True)
        member = directory / 'Example.dll'
        member.write_bytes(b'original')
        expected = {'Example.dll': direct.source.digest(member)}
        metadata = root / 'FrameworkList.xml'
        xml = '<FileList><File Type="Managed" AssemblyName="Example" Path="ref/net11.0/Example.dll" /></FileList>'
        metadata.write_text(xml)
        def verify():
            comparison.verify_pack(root, expected, 'ref/net11.0/', metadata.name)
        verify()
        metadata.write_text('<FileList><Other Path="ref/net11.0/Example.dll" /></FileList>')
        with self.assertRaisesRegex(ValueError, 'listed inventory'):
            verify()
        metadata.write_text('<FileList />')
        with self.assertRaisesRegex(ValueError, 'listed inventory'):
            verify()
        metadata.write_text(xml)
        member.write_bytes(b'changed')
        with self.assertRaisesRegex(ValueError, 'pack digest'):
            verify()
        (directory / 'extra.dll').write_bytes(b'extra')
        with self.assertRaisesRegex(ValueError, 'pack inventory'):
            verify()

    def test_suite_selects_only_test_local_products_and_satellites(self):
        args = SimpleNamespace(bin=self.base, upstream=self.graph)
        sat_dir = self.graph / (forms.PRIMITIVES + '.Tests') / 'Release/net11.0-windows7.0/de'
        sat_dir.mkdir(parents=True)
        (sat_dir / 'System.Windows.Forms.resources.dll').write_bytes(b'sat')
        targets = {name + '.dll': name for name in forms.SUITES[forms.PRIMITIVES]}
        targets['de/System.Windows.Forms.resources.dll'] = 'satellite'
        targets['fr/System.Windows.Forms.resources.dll'] = 'unused-satellite'
        with patch.object(forms, 'verified_runtime', return_value=targets):
            primitives, core = forms.suites(args)
        self.assertEqual(set(primitives.replacements), set(primitives.owners) | {'de/System.Windows.Forms.resources.dll'})
        self.assertEqual(len(primitives.owners), 6)
        self.assertEqual(set(core.replacements), {'System.Private.Windows.Core.dll'})
        self.assertEqual(primitives.baseline['succeeded'], 1323)
        self.assertIsNone(core.baseline)

    def test_desktop_suites_run_rejects_empty_baseline_drift_and_skips_after_broken_control(self):
        out = self.base / 'suite-out'
        args = SimpleNamespace(upstream=self.graph, bin=self.base, dotnet=self.base / 'dotnet',
                               hook=self.base / 'hook.dll', output=out)
        with self.assertRaisesRegex(ValueError, 'at least one'):
            suites.run(args, [])

        src = self.base / 'suite-src'
        src.mkdir()
        (src / 'Demo.Tests.dll').write_bytes(b'tests')
        owner = self.base / 'Demo.dll'
        owner.write_bytes(b'upstream')
        (src / 'Demo.dll').write_bytes(b'upstream')
        graph_dll = self.base / 'graph-Demo.dll'
        graph_dll.write_bytes(b'graph')
        task = suites.Suite(
            product='Demo', source=src, managed=['Demo'],
            owners={'Demo.dll': owner},
            replacements={'Demo.dll': (graph_dll, comparison.digest(graph_dll))},
            baseline=dict(total=10, succeeded=10, failed=0, skipped=0, unrun=0))

        # Control passes with wrong counts vs baseline: graph must NOT be marked passed.
        def fake_subprocess(cmd, *, cwd, env, stdout, stderr, timeout):
            Path(env['DESKTOP_PROBE']).write_text(str(cwd / 'Demo.dll') + '\n', encoding='utf-8')
            stdout.write(b'Test run summary: Passed! - D:/x/Demo.Tests.dll (net11.0|x64)\n'
                         b'  total: 9\n  failed: 0\n  succeeded: 9\n  skipped: 0\n')
            return SimpleNamespace(returncode=0)

        with patch.object(suites.subprocess, 'run', side_effect=fake_subprocess):
            with self.assertRaises(SystemExit):
                suites.run(args, [task])
        results = json.loads((out / 'results.json').read_text(encoding='utf-8'))
        self.assertEqual('failed', results['Demo.Tests.control']['status'])
        self.assertEqual('failed', results['Demo.Tests.graph']['status'])

        # Control fails before producing receipts: graph should be skipped cleanly.
        out2 = self.base / 'suite-out-2'
        args2 = SimpleNamespace(upstream=self.graph, bin=self.base, dotnet=self.base / 'dotnet',
                                hook=self.base / 'hook.dll', output=out2)
        owner.write_bytes(b'mismatch')
        with self.assertRaises(SystemExit):
            suites.run(args2, [task])
        results2 = json.loads((out2 / 'results.json').read_text(encoding='utf-8'))
        self.assertEqual('unrun', results2['Demo.Tests.control']['status'])
        self.assertEqual('skipped', results2['Demo.Tests.graph']['status'])

    def test_compare_and_verified_runtime(self):
        request = self.direct_request()
        direct.select(request)
        out = self.base / 'packs-bin'
        out.mkdir()
        (out / 'expected-layouts.json').write_bytes(request['contract'].read_bytes())
        contract = json.loads(request['contract'].read_text(encoding='utf-8'))
        for folder, prefix, xml_name, items in [
            ('forms_packs.ref', 'ref/net11.0/', 'data/FrameworkList.xml', contract['references']),
            ('forms_packs.runtime', 'runtimes/win-x64/lib/net11.0/', 'data/RuntimeList.xml',
             {k: v for k, v in contract['runtime'].items() if k != 'source.assets.json'}),
        ]:
            pack = out / folder
            entries = []
            for rel in items:
                src_file = self.output / ('ref' if 'ref' in folder else 'runtime') / rel
                dst = pack / (prefix + rel)
                dst.parent.mkdir(parents=True, exist_ok=True)
                dst.write_bytes(src_file.read_bytes())
                culture, _, filename = rel.rpartition('/')
                attrs = f'Type="{"Resources" if culture else "Managed"}" AssemblyName="{filename[:-4]}" Path="{prefix}{rel}"'
                if culture:
                    attrs += f' Culture="{culture}"'
                entries.append(f'<File {attrs} />')
            xml = pack / xml_name
            xml.parent.mkdir(parents=True, exist_ok=True)
            xml.write_text('<FileList>' + ''.join(entries) + '</FileList>', encoding='utf-8')
        targets = comparison.verified_runtime(out)
        self.assertEqual(74, len(targets))
        owners = {**live.OWNERS, **live.DESIGN_FACADES, 'System.Windows.Forms.Design': 'System.Windows.Forms.Design'}
        rows = {}
        for rel, sha in targets.items():
            name = Path(rel).stem.removesuffix('.resources')
            kind = 'satellites' if '/' in rel else 'source' if name in owners else 'packages'
            folder = owners.get(name, 'ScratchProject') + '/Release/net11.0/'
            cpath = 'artifacts/bin/' + folder + ('win-x64/' if kind == 'packages' else '') + rel
            rows[cpath.casefold()] = dict(path=cpath, sha256=sha)
        report = comparison.compare(rows, out)
        self.assertEqual(set(report['groups']), {'source', 'packages', 'satellites'})
        self.assertEqual(13, len(report['groups']['source']))
        self.assertEqual(9, len(report['groups']['packages']))
        self.assertEqual(52, len(report['groups']['satellites']))
        # Native product under a WinForms owner (case-insensitively) must fail.
        rows['artifacts/bin/system.windows.forms/release/net11.0/native/bad.dll'] = dict(
            path='artifacts/bin/system.windows.forms/release/net11.0/native/bad.dll', sha256='0' * 64)
        with self.assertRaisesRegex(ValueError, 'Unexpected native'):
            comparison.compare(rows, out)

    def test_suite_rejects_incomplete_or_changed_results(self):
        fixture = """Test run summary: Passed! - D:/out/Forms.Tests.dll (net11.0|x64)
  total: 15
  failed: 0
  succeeded: 12
  skipped: 3
"""
        result = suites.summary(fixture, 'Forms.Tests')
        self.assertEqual(result, dict(total=15, failed=0, succeeded=12, skipped=3, unrun=0))
        self.assertEqual(suites.summary(fixture.replace('15', '16'), 'Forms.Tests')['unrun'], 1)
        for bad in [fixture + fixture, fixture.replace('x64', 'x86'), fixture.replace('15', '14'),
                    fixture.replace('Forms.Tests', 'Wrong.Tests'), fixture.replace('skipped:', 'missing:')]:
            with self.assertRaises(ValueError):
                suites.summary(bad, 'Forms.Tests')
        for change in [dict(failed=1), dict(unrun=1), dict(succeeded=0), dict(skipped=2)]:
            self.assertFalse(suites.passed(dict(result, **change), 0, result))
        self.assertFalse(suites.passed(result, 1, result))

    def test_suite_requires_loaded_pack_product(self):
        dll = 'Forms.dll'
        pack = self.base / dll
        pack.write_bytes(b'graph')
        work = self.base / 'tests'
        work.mkdir()
        local = work / dll
        local.write_bytes(pack.read_bytes())
        expected = {dll: pack}
        self.assertEqual(suites.loaded(dll, work, expected, [str(local)])[dll]['sha256'], comparison.digest(pack))
        for paths in [[], [str(pack)], [str(local), str(pack)]]:
            with self.assertRaises(ValueError):
                suites.loaded(dll, work, expected, paths)
        local.write_bytes(b'control')
        with self.assertRaises(ValueError):
            suites.loaded(dll, work, expected, [str(local)])

    def test_missing_satellite_fails_direct_selection(self):
        request = self.direct_request()
        next(self.graph.rglob('*.resources.dll')).unlink()
        with self.assertRaisesRegex(ValueError, 'satellite inventory'):
            direct.select(request)

    def test_selector_runs_with_only_its_declared_sources(self):
        (self.base / 'BUILD.bazel').write_text('# producer')
        workspace = self.base / 'app'
        direct.prepare(self.base, workspace)
        declaration = (workspace / 'BUILD.bazel').read_text()
        sources = declaration.split('py_binary(name="selector",srcs=')[1].split(',main=')[0]
        isolated = self.base / 'selector'
        isolated.mkdir()
        for source in json.loads(sources):
            shutil.copyfile(workspace / source, isolated / source)
        request = self.direct_request()
        path = isolated / 'request.json'
        path.write_text(json.dumps(request, default=str))
        subprocess.run([sys.executable, '-E', '-s', 'winforms_direct.py', str(path)], cwd=isolated, check=True)
        contract = json.loads(request['contract'].read_text())
        self.assertEqual(22, len(contract['references']))
        self.assertEqual(75, len(contract['runtime']))

    def test_direct_consumer_requires_no_prebuilt_products(self):
        build = self.base / 'BUILD.bazel'
        build.write_text('# producer\n')
        for index in range(2):
            workspace = self.base / ('app' + str(index))
            direct.prepare(self.base, workspace)
            self.assertFalse((workspace / 'assets').exists())
            self.assertFalse((workspace / 'producer').exists())
            project = ET.parse(workspace / 'Consumer.csproj')
            private = {item.get('Include') for item in project.iter('Reference') if item.findtext('Private') == 'true'}
            self.assertEqual({'System.Drawing', 'Microsoft.VisualBasic'}, private)
            copies = {item.get('Link') for item in project.iter('None')}
            self.assertTrue({'System.Drawing.dll', 'Microsoft.VisualBasic.dll'}.isdisjoint(copies))
            self.assertIn('System.Windows.Forms.dll', copies)
            declaration = (workspace / 'BUILD.bazel').read_text()
            self.assertIn('workspace="@winforms_live//:forms_workspace"', declaration)
            self.assertIn('archives="@winforms_live//:forms_archives"', declaration)
            self.assertIn('inputs={":forms_references":"assets/ref",":forms_runtime":"assets/runtime"}', declaration)
        self.assertEqual(1, build.read_text().count('output_group="workspace"'))
        # Refuse to mutate a Git checkout producer.
        (self.base / '.git').mkdir()
        with self.assertRaisesRegex(ValueError, 'Git checkout'):
            direct.declare_packs(self.base, self.base / 'app-git')
        (self.base / '.git').rmdir()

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
