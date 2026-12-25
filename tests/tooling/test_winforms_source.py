"""Portable source asset/layout controls; real STA execution requires Windows x64."""
import copy
import hashlib
import json
import os
import shutil
import subprocess
from pathlib import Path
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'graph_build'))
import winforms_source as probe


class WinFormsSourceTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix='winforms-assets-')
        self.addCleanup(self.temporary.cleanup)
        self.base = Path(self.temporary.name)
        self.source = self.base / 'producer'
        self.source.mkdir()
        self.manifest = dict(schemaVersion=1, sourceCommit='b49a70610a82133a395227d80efce1ed2c296131',
                             assemblies={}, resources=[])
        for name in sorted(probe.REQUIRED):
            self.manifest['assemblies'][name] = {
                kind: self.make_asset(folder + '/' + name + '.dll', (kind + name).encode())
                for kind, folder in [('reference', 'refs'), ('runtime', 'impl')]}
        resource = self.make_asset('satellites/de/System.Windows.Forms.resources.dll', b'german-resource')
        self.manifest['resources'].append(dict(resource, destination='de/System.Windows.Forms.resources.dll'))

    def make_asset(self, name, data):
        path = self.source / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
        return dict(path=name, sha256=hashlib.sha256(data).hexdigest())

    def test_portable_stage_keeps_reference_and_runtime_bytes_separate(self):
        output = self.base / 'workspace'
        records = probe.prepare(self.manifest, self.source, output)
        self.assertEqual(2 * len(probe.REQUIRED) + 1, len(records['assets']))
        name = 'System.Windows.Forms'
        self.assertNotEqual((output / ('assets/ref/' + name + '.dll')).read_bytes(),
                            (output / ('assets/runtime/' + name + '.dll')).read_bytes())
        probe.verify_output(output / 'assets/runtime', self.manifest)
        runtime = json.loads((output / 'assets/runtime/source.assets.json').read_text())
        self.assertEqual(self.manifest['sourceCommit'], runtime['sourceCommit'])
        self.assertEqual(sorted(probe.REQUIRED), [item['name'] for item in runtime['assemblies']])

    def test_loaded_inventory_requires_matching_paths_digests_and_controls(self):
        output = self.base / 'workspace'
        probe.prepare(self.manifest, self.source, output)
        root = output / 'assets/runtime'
        loaded = dict(sourceCommit=self.manifest['sourceCommit'], directory=str(root),
                      controls=dict(apartment='STA', form=True, button=True, clicks=2),
                      assemblies={name: dict(path=str(root / (name + '.dll')), sha256=pair['runtime']['sha256'])
                                  for name, pair in self.manifest['assemblies'].items()})
        probe.verify_loaded(loaded, self.manifest)
        for change in [dict(apartment='MTA'), dict(form=False), dict(button=False), dict(clicks=1)]:
            with self.assertRaisesRegex(ValueError, 'STA'):
                probe.verify_loaded(dict(loaded, controls=dict(loaded['controls'], **change)), self.manifest)
        with self.assertRaisesRegex(ValueError, 'inventory'):
            probe.verify_loaded(dict(loaded, assemblies={}), self.manifest)
        for change in [dict(path=str(self.base / 'System.Windows.Forms.dll')), dict(sha256='0' * 64)]:
            altered = copy.deepcopy(loaded)
            altered['assemblies']['System.Windows.Forms'].update(change)
            with self.assertRaisesRegex(ValueError, 'unexpected product'):
                probe.verify_loaded(altered, self.manifest)
        # The launcher deletes the application directory after emitting the receipt.
        shutil.rmtree(root)
        probe.verify_loaded(loaded, self.manifest)

    def test_disposable_copy_runs_before_only_forms_dll_is_removed(self):
        workspace = self.base / 'workspace'
        probe.prepare(self.manifest, self.source, workspace)
        staged = workspace / 'assets/runtime'
        (staged / 'Consumer.dll').write_bytes(b'app')
        output = self.base / 'disposable'
        loaded = dict(dotnet=str(self.base / 'dotnet'), directory=str(self.base / 'deleted'))
        calls = []
        def command(name, arguments, cwd, env, success=True):
            calls.append(name)
            self.assertEqual([loaded['dotnet'], output / 'Consumer.dll'], arguments)
            self.assertEqual(output, cwd)
            self.assertEqual('0', env['DOTNET_MULTILEVEL_LOOKUP'])
            if success:
                probe.verify_output(output, self.manifest)
                receipt = dict(sourceCommit=self.manifest['sourceCommit'], directory=str(output),
                               controls=dict(apartment='STA', form=True, button=True, clicks=2),
                               assemblies={key: dict(path=str(output / (key + '.dll')), sha256=pair['runtime']['sha256'])
                                           for key, pair in self.manifest['assemblies'].items()})
                return 'SOURCE-RECEIPT:' + json.dumps(receipt) + '\nWINFORMS-SOURCE:STA:2'
            self.assertEqual({'System.Windows.Forms.dll'}, {f.name for f in staged.iterdir()} - {f.name for f in output.iterdir()})
            return 'Missing source runtime product: System.Windows.Forms'
        probe.verify_copy(command, staged, output, loaded, self.manifest, {})
        self.assertEqual(['copied-app', 'missing-product'], calls)
        probe.verify_output(staged, self.manifest)

    def test_project_selects_source_references_without_implicit_desktop_framework(self):
        output = self.base / 'workspace'
        probe.prepare(self.manifest, self.source, output)
        project = ET.fromstring((output / 'Consumer.csproj').read_text())
        self.assertFalse(list(project.iter('UseWindowsForms')))
        self.assertFalse(list(project.iter('FrameworkReference')))
        references = list(project.iter('Reference'))
        self.assertEqual(probe.REQUIRED, {item.attrib['Include'] for item in references})
        for item in references:
            self.assertEqual('source/ref/' + item.attrib['Include'] + '.dll', item.findtext('HintPath'))
            self.assertEqual('false', item.findtext('Private'))
        self.assertEqual('false', project.findtext('.//EnableDefaultNoneItems'))
        targets = (output / 'Directory.Build.targets').read_text(encoding='utf-8')
        self.assertTrue(all(node.get('Condition') == "'$(MSBuildProjectFile)' == 'Consumer.csproj'"
                            for node in ET.fromstring(targets).iter('Target')))
        self.assertIn('/source/ref/', targets)
        self.assertNotIn('/assets/ref/', targets)
        build = (output / 'BUILD.bazel').read_text(encoding='utf-8')
        self.assertIn('"assets/ref/System.Windows.Forms.dll": "source/ref/System.Windows.Forms.dll"', build)
        self.assertIn('"assets/runtime/de/System.Windows.Forms.resources.dll"', build)

    def test_missing_asset_fails_before_workspace_is_created(self):
        (self.source / self.manifest['assemblies']['System.Windows.Forms']['runtime']['path']).unlink()
        output = self.base / 'workspace'
        with self.assertRaisesRegex(ValueError, 'Missing source asset'):
            probe.prepare(self.manifest, self.source, output)
        self.assertFalse(output.exists())

    def test_changed_producer_bytes_rejected(self):
        item = self.manifest['assemblies']['Accessibility']['runtime']
        (self.source / item['path']).write_bytes(b'changed')
        with self.assertRaisesRegex(ValueError, 'digest mismatch'):
            probe.validate(self.manifest, self.source)

    def test_missing_required_selection_rejected(self):
        del self.manifest['assemblies']['System.Drawing.Common']
        with self.assertRaisesRegex(ValueError, 'Missing required source assemblies'):
            probe.validate(self.manifest, self.source)

    def test_source_paths_cannot_escape_or_use_platform_specific_spellings(self):
        for path in ['../outside.dll', '/outside.dll', 'C:/outside.dll', 'ref/../outside.dll',
                     'ref//outside.dll', 'ref/./outside.dll', 'ref\\outside.dll']:
            with self.subTest(path=path):
                manifest = copy.deepcopy(self.manifest)
                manifest['assemblies']['Accessibility']['runtime']['path'] = path
                with self.assertRaisesRegex(ValueError, 'portable relative'):
                    probe.validate(manifest, self.source)

    def test_symlinked_asset_or_parent_rejected(self):
        original = self.source / 'impl/Accessibility.dll'
        actual = self.base / 'outside.dll'
        original.rename(actual)
        original.symlink_to(actual)
        with self.assertRaisesRegex(ValueError, 'symlink'):
            probe.validate(self.manifest, self.source)
        original.unlink()
        actual.rename(original)
        (self.source / 'impl').rename(self.source / 'actual')
        (self.source / 'impl').symlink_to(self.source / 'actual', target_is_directory=True)
        with self.assertRaisesRegex(ValueError, 'symlink'):
            probe.validate(self.manifest, self.source)

    def test_case_colliding_names_rejected_for_windows(self):
        self.manifest['assemblies']['accessibility'] = {
            kind: self.make_asset(kind + '/accessibility.dll', b'collision')
            for kind in ['reference', 'runtime']}
        with self.assertRaisesRegex(ValueError, 'Duplicate asset destination'):
            probe.validate(self.manifest, self.source)

    def test_bad_digest_and_filename_rejected(self):
        item = self.manifest['assemblies']['Accessibility']['runtime']
        original = dict(item)
        item['sha256'] = 'Z' * 64
        with self.assertRaisesRegex(ValueError, 'SHA-256'):
            probe.validate(self.manifest, self.source)
        item.update(original)
        item.update(self.make_asset('impl/Wrong.dll', b'wrong'))
        with self.assertRaisesRegex(ValueError, 'filename must match'):
            probe.validate(self.manifest, self.source)

    def test_resource_destination_and_owner_rejected(self):
        for destination in ['../outside.dll', 'de/Unknown.resources.dll', 'de/file.dll', 'nested/de/System.Windows.Forms.resources.dll']:
            with self.subTest(destination=destination):
                manifest = copy.deepcopy(self.manifest)
                manifest['resources'][0]['destination'] = destination
                with self.assertRaises(ValueError):
                    probe.validate(manifest, self.source)
        self.manifest['resources'].append(dict(self.manifest['resources'][0]))
        with self.assertRaisesRegex(ValueError, 'Duplicate asset destination'):
            probe.validate(self.manifest, self.source)

    def test_staged_product_and_resource_changes_rejected(self):
        output = self.base / 'workspace'
        probe.prepare(self.manifest, self.source, output)
        runtime = output / 'assets/runtime'
        product = runtime / 'System.Windows.Forms.dll'
        original = product.read_bytes()
        product.unlink()
        with self.assertRaisesRegex(ValueError, 'Missing or changed staged runtime product'):
            probe.verify_output(runtime, self.manifest)
        product.write_bytes(original)
        (runtime / 'de/System.Windows.Forms.resources.dll').write_bytes(b'changed')
        with self.assertRaisesRegex(ValueError, 'Missing or changed staged resource'):
            probe.verify_output(runtime, self.manifest)


    def test_compiler_inventory_requires_each_source_reference(self):
        lines = ['C:/execroot/workspace/assets/ref/' + name + '.dll|' + self.manifest['assemblies'][name]['reference']['sha256'] for name in sorted(probe.REQUIRED)]
        probe.verify_references(lines, self.manifest)
        probe.verify_references(lines, self.manifest, asset_prefix='assets')
        probe.verify_references([path.replace('/', chr(92)) for path in lines], self.manifest)
        with self.assertRaisesRegex(ValueError, 'Compiler did not select'):
            probe.verify_references(lines, self.manifest, asset_prefix='source')
        for bad in [[], lines + [lines[0]], [line.rsplit('|', 1)[0] + '|' + '0' * 64 for line in lines], [path.replace('/assets/ref/', '/sdk/ref/') for path in lines]]:
            with self.subTest(lines=bad):
                with self.assertRaisesRegex(ValueError, 'Compiler did not select'):
                    probe.verify_references(bad, self.manifest)


    def test_readonly_bazel_outputs_can_be_copied_for_missing_product_control(self):
        workspace = self.base / 'workspace'
        probe.prepare(self.manifest, self.source, workspace)
        source = workspace / 'assets/runtime'
        for path in source.rglob('*'):
            path.chmod(0o555 if path.is_dir() else 0o444)
        source.chmod(0o555)
        try:
            target = self.base / 'missing'
            probe.copy_runtime(source, target)
            probe.verify_output(target, self.manifest)
            (target / 'System.Windows.Forms.dll').unlink()
            with self.assertRaisesRegex(ValueError, 'Missing or changed staged runtime product'):
                probe.verify_output(target, self.manifest)
            self.assertTrue((source / 'System.Windows.Forms.dll').is_file())
        finally:
            source.chmod(0o755)
            for path in source.rglob('*'):
                path.chmod(0o755 if path.is_dir() else 0o644)


    def test_compiler_inventory_cli(self):
        manifest = self.base / 'manifest.json'
        manifest.write_text(json.dumps(self.manifest))
        inventory = self.base / 'compiler.txt'
        inventory.write_text('\n'.join(
            '/workspace/assets/ref/' + name + '.dll|' + pair['reference']['sha256']
            for name, pair in self.manifest['assemblies'].items()))
        result = subprocess.run([sys.executable, str(probe.__file__), 'verify-references',
                                 str(manifest), str(inventory)], capture_output=True, text=True, timeout=30)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn('Compiler references match', result.stdout)

    def test_existing_workspace_is_not_overwritten(self):
        output = self.base / 'workspace'
        output.mkdir()
        sentinel = output / 'sentinel'
        sentinel.write_text('preserve')
        with self.assertRaises(FileExistsError):
            probe.prepare(self.manifest, self.source, output)
        self.assertEqual('preserve', sentinel.read_text())

    def test_schema_and_provenance_rejected(self):
        for key, value in [('schemaVersion', 2), ('sourceCommit', 'short'), ('extra', True)]:
            with self.subTest(key=key):
                manifest = dict(self.manifest)
                manifest[key] = value
                with self.assertRaises(ValueError):
                    probe.validate(manifest, self.source)

class WinFormsGuardTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        sdk = os.environ.get('RULES_MSBUILD_DOTNET_ROOT')
        if not sdk:
            raise unittest.SkipTest('Set RULES_MSBUILD_DOTNET_ROOT to run portable managed guard controls')
        cls.temporary = tempfile.TemporaryDirectory(prefix='winforms-guard-')
        cls.addClassCleanup(cls.temporary.cleanup)
        cls.root = Path(cls.temporary.name)
        cls.dotnet = Path(sdk) / ('dotnet.exe' if os.name == 'nt' else 'dotnet')
        (cls.root / 'Consumer.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework>'
            '<OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>'
            '<UseAppHost>false</UseAppHost></PropertyGroup></Project>')
        (cls.root / 'NuGet.Config').write_text('<configuration><packageSources><clear /></packageSources></configuration>')
        (cls.root / 'Program.cs').write_text((probe.ROOT / 'tests/graph_build/WinFormsConsumer.cs.txt').read_text())
        # Only the guard is executed. These inert types allow compiling its real source
        # without Windows reference packs; this does not qualify controls or rendering.
        (cls.root / 'Stubs.cs').write_text("""
namespace System.Windows.Forms;
internal sealed class Form : IDisposable
{
    public List<Button> Controls { get; } = [];
    public bool IsHandleCreated => false;
    public void Show() { }
    public void Close() { }
    public void Dispose() { }
}
internal sealed class Button : IDisposable
{
    public bool IsHandleCreated => false;
    public string Text { get; set; } = "";
    public event EventHandler? Click;
    public void PerformClick() => Click?.Invoke(this, EventArgs.Empty);
    public void Dispose() { }
}
internal static class Application
{
    public static void DoEvents() { }
}
""")
        result = subprocess.run([str(cls.dotnet), 'build', 'Consumer.csproj', '-c', 'Release', '-v:q'],
                                cwd=cls.root, capture_output=True, text=True, timeout=120)
        if result.returncode:
            raise AssertionError(result.stdout + result.stderr)
        cls.output = cls.root / 'bin/Release/net11.0'

    def test_pack_tool_blocks_consumer_build_targets(self):
        project = self.root / 'consumer/external/rules/tests/desktop/packs'
        project.mkdir(parents=True)
        (self.root / 'consumer/Directory.Build.targets').write_text(
            '<Project><Target Name="ConsumerOnly" BeforeTargets="CoreCompile">'
            '<Error Text="unexpected consumer import" /></Target></Project>')
        sources = probe.ROOT / 'tests/desktop/packs'
        for name in ['WinFormsPacks.csproj', 'WinFormsPacks.cs.txt', 'PackMetadata.cs.txt']:
            shutil.copyfile(sources / name, project / name)
        def build():
            return subprocess.run([str(self.dotnet), 'build', 'WinFormsPacks.csproj', '-c', 'Release', '-v:q'],
                                  cwd=project, capture_output=True, text=True, timeout=120)
        failed = build()
        self.assertNotEqual(0, failed.returncode)
        self.assertIn('unexpected consumer import', failed.stdout + failed.stderr)
        shutil.copyfile(sources / 'Directory.Build.props', project / 'Directory.Build.props')
        passed = build()
        self.assertEqual(0, passed.returncode, passed.stdout + passed.stderr)

    def invoke(self, data=None, matching_digest=False, resources=None):
        product = self.output / 'System.Windows.Forms.dll'
        product.unlink(missing_ok=True)
        expected = '0' * 64
        if data is not None:
            product.write_bytes(data)
            if matching_digest:
                expected = hashlib.sha256(data).hexdigest()
        payload = dict(
            sourceCommit='b49a70610a82133a395227d80efce1ed2c296131',
            assemblies=[dict(name='System.Windows.Forms', sha256=expected)])
        if resources is not None:
            payload['resources'] = resources
        (self.output / 'source.assets.json').write_text(json.dumps(payload), encoding='utf-8')
        return subprocess.run([str(self.dotnet), str(self.output / 'Consumer.dll')],
                              cwd=self.output, capture_output=True, text=True, timeout=30)

    def test_real_guard_rejects_missing_product_before_loading_controls(self):
        result = self.invoke()
        self.assertNotEqual(0, result.returncode)
        self.assertIn('Missing source runtime product: System.Windows.Forms', result.stderr)
        self.assertNotIn('WINFORMS-SOURCE:STA:', result.stdout)

    def test_real_guard_rejects_changed_runtime_bytes(self):
        result = self.invoke(b'different bytes')
        self.assertNotEqual(0, result.returncode)
        self.assertIn('Source runtime product mismatch: System.Windows.Forms', result.stderr)

    def test_real_guard_rejects_wrong_assembly_identity_even_with_matching_digest(self):
        result = self.invoke((self.output / 'Consumer.dll').read_bytes(), matching_digest=True)
        self.assertNotEqual(0, result.returncode)
        self.assertIn('Source runtime product mismatch: System.Windows.Forms', result.stderr)

    def test_real_guard_rejects_missing_or_tampered_satellite_resource(self):
        satellite = self.output / 'de/System.Windows.Forms.resources.dll'
        satellite.unlink(missing_ok=True)
        (self.output / 'source.assets.json').write_text(json.dumps(dict(
            sourceCommit='b49a70610a82133a395227d80efce1ed2c296131',
            assemblies=[],
            resources=[dict(destination='de/System.Windows.Forms.resources.dll', sha256='0' * 64)])), encoding='utf-8')
        result = subprocess.run([str(self.dotnet), str(self.output / 'Consumer.dll')],
                                cwd=self.output, capture_output=True, text=True, timeout=30)
        self.assertNotEqual(0, result.returncode)
        self.assertIn('Missing source runtime resource: de/System.Windows.Forms.resources.dll', result.stderr)
        satellite.parent.mkdir(exist_ok=True)
        satellite.write_bytes(b'tampered')
        try:
            result = subprocess.run([str(self.dotnet), str(self.output / 'Consumer.dll')],
                                    cwd=self.output, capture_output=True, text=True, timeout=30)
            self.assertNotEqual(0, result.returncode)
            self.assertIn('Source runtime resource mismatch: de/System.Windows.Forms.resources.dll', result.stderr)
        finally:
            satellite.unlink(missing_ok=True)


if __name__ == '__main__':
    unittest.main()
