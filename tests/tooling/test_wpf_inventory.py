"""WPF inventory controls use owner paths, including the independent reference projects."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest
import xml.etree.ElementTree as ET

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'graph_build'))
import wpf_inventory as wpf
import wpf_suites as suites
import desktop_suites as desktop


class WpfInventoryTests(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.props = ET.fromstring('''<Project><PropertyGroup>
          <ExternalShippingProjects>WindowsBase;PresentationBuildTasks;DirectWriteForwarder;System.Printing;wpfgfx</ExternalShippingProjects>
          <ExternalHandCraftedReferenceProjects>PresentationFramework.Fluent-ref</ExternalHandCraftedReferenceProjects>
          <WindowsDesktopSdkProject>PresentationBuildTasks</WindowsDesktopSdkProject>
          <CycleBreakerProjects>System.Printing-PresentationFramework-api-cycle</CycleBreakerProjects>
        </PropertyGroup></Project>''')
        self.rows = {}

    def add(self, name, value='a'):
        self.rows[name] = dict(path=name, sha256=value * 64)

    def test_owners_only(self):
        for name in ('WindowsBase', 'WindowsBase.Tests', 'PresentationBuildTasks'):
            self.add(f'{name}/x64/Release/net11.0/WindowsBase.dll')
        self.add('PresentationFramework.Fluent-ref/Release/net11.0/Fluent.dll')
        self.add('System.Printing-PresentationFramework-api-cycle/x64/Release/net11.0/System.Printing.dll', 'b')
        self.add('PresentationNative/x64/Release/PresentationNative_cor3.dll')
        self.add('wpfgfx/x64/Release/wpfgfx_cor3.dll')
        items, forbidden = wpf.select(self.rows, self.props)
        self.assertEqual('b' * 64, next(iter(forbidden)))
        self.assertEqual(4, len(items))
        self.assertEqual('reference', items['Fluent.dll']['group'])
        self.assertEqual(wpf.DNCENG, items['native/PresentationNative_cor3.dll']['origin'])
        self.assertIn('bilinearspan.lib', items['native/wpfgfx_cor3.dll']['origin'])

    def test_mixed_mode_projects_must_agree_on_host(self):
        for name in ('DirectWriteForwarder', 'System.Printing'):
            self.add(f'{name}/x64/Release/net11.0/Ijwhost.dll')
        items, _ = wpf.select(self.rows, self.props)
        self.assertEqual(2, len(items['native/Ijwhost.dll']['paths']))
        self.add('System.Printing/x64/Release/net11.0/Ijwhost.dll', 'b')
        with self.assertRaisesRegex(ValueError, 'Conflicting control'):
            wpf.select(self.rows, self.props)

    def test_incomplete_localizations(self):
        self.add('WindowsBase/x64/Release/net11.0/de/WindowsBase.resources.dll')
        with self.assertRaisesRegex(ValueError, 'Incomplete satellite'):
            wpf.select(self.rows, self.props)

    def test_distinguishes_changed_bytes_missing_extra_and_cycle_substitution(self):
        self.add('PresentationFramework.Fluent-ref/Release/net11.0/Fluent.dll')
        items, _ = wpf.select(self.rows, self.props)
        extra = self.root / 'Other.dll'
        extra.write_bytes(b'different')
        result = wpf.compare(items, {}, self.root, 'references')
        self.assertEqual(['Fluent.dll'], result['missing'])
        self.assertEqual(['Other.dll'], result['extra'])
        product = extra.rename(self.root / 'Fluent.dll')
        self.assertFalse(wpf.compare(items, {}, self.root, 'references')['identical'])
        with self.assertRaisesRegex(ValueError, 'cycle breaker'):
            wpf.compare(items, {wpf.digest(product): 'cycle'}, self.root, 'references')

    def test_workspace_must_match_runtime_even_when_both_differ_from_control(self):
        path = 'WindowsBase/x64/Release/net11.0/WindowsBase.dll'
        self.add(path)
        items, _ = wpf.select(self.rows, self.props)
        owner = self.root / 'artifacts/bin' / path
        runtime = self.root / 'runtime/lib/net11.0/WindowsBase.dll'
        for product in owner, runtime:
            product.parent.mkdir(parents=True)
            product.write_bytes(b'new')
        hashes = wpf.compare(items, {}, self.root, 'workspace')['sha256']
        report = wpf.compare(items, {}, self.root / 'runtime', 'runtime', hashes)
        self.assertEqual([], report['missing'])
        self.assertEqual([], report['extra'])
        runtime.write_bytes(b'wrong')
        with self.assertRaisesRegex(ValueError, 'differs from workspace'):
            wpf.compare(items, {}, self.root / 'runtime', 'runtime', hashes)


PACKS = Path(__file__).resolve().parents[1] / 'desktop/packs'


class WpfPackTests(unittest.TestCase):
    def test_control_counts_and_roles(self):
        contract = json.loads((PACKS / 'wpf.json').read_text())
        self.assertEqual([29, 23, 13, 13, 6, 8], [len(contract[k]) for k in
                         ['managed', 'references', 'satellites', 'cultures', 'native', 'excludedCycles']])
        self.assertEqual(2, len(contract['native']['Ijwhost.dll']))
        self.assertTrue(set(contract['references']) <= set(contract['managed']))
        self.assertTrue(set(contract['satellites']) <= set(contract['managed']))

    def test_suite_owners_and_native_bindings(self):
        contract = json.loads((PACKS / 'wpf.json').read_text())
        for name, size in [('System.Xaml', 19), ('WindowsBase', 78), ('PresentationCore', 51)]:
            members = dict(suites.members(name, contract))
            self.assertEqual(len(members), size)
            self.assertEqual('Ijwhost.dll' in members, name != 'System.Xaml')
            self.assertEqual(members[name + '.dll'], [f'{name}/x64/Release/net11.0/{name}.dll'])
        self.assertEqual(suites.D02['WindowsBase']['skipped'], 2)
        self.assertEqual(suites.D02['System.Xaml']['total'], 2394)

    def test_suite_rejects_wrong_owner_and_changed_bytes(self):
        with TemporaryDirectory() as temp:
            root = Path(temp)
            layout = root / 'wpf_packs.runtime/runtimes/win-x64'
            graph = root / 'graph.graph/workspace/artifacts/bin'
            product = 'System.Xaml'
            name = product + '.dll'
            key = 'runtimes/win-x64/lib/net11.0/' + name
            owner = f'{product}/x64/Release/net11.0/{name}'
            for file in (root / owner, root / 'System.Xaml.Tests/x64/Release/net11.0' / name,
                         graph / owner, layout / 'lib/net11.0' / name):
                file.parent.mkdir(parents=True)
                file.write_bytes(b'graph' if file.is_relative_to(graph) or file.is_relative_to(layout) else b'control')
            contract = dict(native={}, satellites=[], excludedCycles={})
            manifest = {key: dict(paths=[owner], sha256=wpf.digest(graph / owner))}
            runtime_xml = root / 'wpf_packs.runtime/data/RuntimeList.xml'
            runtime_xml.parent.mkdir(parents=True, exist_ok=True)
            runtime_xml.write_text(
                f'<FileList><File Type="Managed" AssemblyName="{product}" Path="{key}" /></FileList>',
                encoding='utf-8')
            task = suites.suite(root, root, product, contract, manifest)
            desktop.stage(task, root / 'copy', True)
            self.assertEqual((root / 'copy' / name).read_bytes(), b'graph')
            runtime_xml.write_text('<FileList />', encoding='utf-8')
            with self.assertRaisesRegex(ValueError, 'file list'):
                suites.suite(root, root, product, contract, manifest)
            runtime_xml.write_text(
                f'<FileList><File Type="Managed" AssemblyName="{product}" Path="{key}" /></FileList>',
                encoding='utf-8')
            contract['excludedCycles'] = {manifest[key]['sha256']: 'cycle'}
            with self.assertRaisesRegex(ValueError, 'owner'):
                suites.suite(root, root, product, contract, manifest)
            contract['excludedCycles'].clear()
            manifest[key]['paths'] = ['System.Xaml-ref/Release/net11.0/' + name]
            with self.assertRaisesRegex(ValueError, 'owner'):
                suites.suite(root, root, product, contract, manifest)
            (layout / 'lib/net11.0' / name).write_bytes(b'changed')
            with self.assertRaisesRegex(ValueError, 'Changed pack member'):
                desktop.stage(task, root / 'bad', True)
            (root / owner).write_bytes(b'changed')
            with self.assertRaisesRegex(ValueError, 'Wrong upstream product'):
                desktop.stage(task, root / 'bad-control', False)

    def test_compare_rejects_symlinked_ancestor_directory(self):
        with TemporaryDirectory() as temp:
            root = Path(temp)
            actual = root / 'actual'
            actual.mkdir()
            (actual / 'Fluent.dll').write_bytes(b'ref')
            layout = root / 'layout'
            layout.mkdir()
            (layout / 'sub').symlink_to(actual, target_is_directory=True)
            items = {'sub/Fluent.dll': dict(paths=['Fluent-ref/Release/net11.0/Fluent.dll'],
                                            group='reference', sha256=wpf.digest(actual / 'Fluent.dll'))}
            with self.assertRaisesRegex(ValueError, 'regular DLL'):
                wpf.compare(items, {}, layout, 'references')

    def test_wpf_driver_scripts_compile_without_warnings(self):
        sdk = os.environ.get('RULES_MSBUILD_DOTNET_ROOT')
        if not sdk:
            self.skipTest('Set RULES_MSBUILD_DOTNET_ROOT to compile-check WPF C# drivers')
        dotnet = Path(sdk) / ('dotnet.exe' if os.name == 'nt' else 'dotnet')
        drivers = Path(__file__).resolve().parents[1] / 'graph_build/upstream/wpf'
        with TemporaryDirectory() as temp:
            root = Path(temp)
            (root / 'NuGet.Config').write_text('<configuration><packageSources><clear /></packageSources></configuration>', encoding='utf-8')
            for name in ('Build.cs', 'Runtime.cs', 'Verify.cs'):
                proj_dir = root / name[:-3]
                proj_dir.mkdir()
                (proj_dir / 'Check.csproj').write_text(
                    '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
                    '<TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType>'
                    '<ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>'
                    '<Features>FileBasedProgram</Features><UseSharedCompilation>false</UseSharedCompilation>'
                    '<TreatWarningsAsErrors>true</TreatWarningsAsErrors><EnableDefaultCompileItems>false</EnableDefaultCompileItems>'
                    '<NuGetAudit>false</NuGetAudit></PropertyGroup>'
                    f'<ItemGroup><Compile Include="{drivers / name}" /></ItemGroup></Project>', encoding='utf-8')
                result = subprocess.run([str(dotnet), 'build', str(proj_dir / 'Check.csproj'), '-v:q'],
                                        cwd=root, capture_output=True, text=True, timeout=120)
                self.assertEqual(0, result.returncode, name + ':\n' + result.stdout + result.stderr)

    def test_managed_pack_and_rejections(self):
        sdk = os.environ.get('RULES_MSBUILD_DOTNET_ROOT')
        if not sdk:
            self.skipTest('Set RULES_MSBUILD_DOTNET_ROOT for the PE fixture')
        dotnet = Path(sdk) / ('dotnet.exe' if os.name == 'nt' else 'dotnet')
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        root = Path(temp.name)
        tool = root / 'tool'
        tool.mkdir()
        for source in ('WpfPacks.csproj', 'PackMetadata.cs.txt', 'WpfPacks.cs.txt', 'Directory.Build.props'):
            shutil.copyfile(PACKS / source, tool / source)
        (root / 'NuGet.Config').write_text('<configuration><packageSources><clear /></packageSources></configuration>')
        app = root / 'app'
        app.mkdir()
        (app / 'Probe.csproj').write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
                                         '<TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>')
        (app / 'Program.cs').write_text('public class Probe { public int Value => 1; }')
        (app / 'Caption.de.resx').write_text('<root><data name="Text"><value>Test</value></data></root>')
        for project in (app, tool):
            result = subprocess.run([dotnet, 'build', '-c', 'Release', '-v:q'], cwd=project,
                                    capture_output=True, text=True, timeout=120)
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)

        control_reference = 'Probe-ref/Release/net11.0/Probe.dll'
        files = {'Probe.dll': 'Probe-ref/x64/Release/net11.0/Probe.dll',
                 'lib/net11.0/Probe.dll': 'Probe/x64/Release/net11.0/Probe.dll',
                 'lib/net11.0/de/Probe.resources.dll': 'Probe/x64/Release/net11.0/de/Probe.resources.dll'}
        selected = {}
        for target, owner in files.items():
            dest = root / 'artifacts/bin' / owner
            dest.parent.mkdir(parents=True, exist_ok=True)
            ref = target == 'Probe.dll'
            src = app / ('obj/Release/net11.0/ref/Probe.dll' if ref else target.replace('lib/', 'bin/Release/'))
            shutil.copyfile(src, dest)
            role = 'reference' if ref else 'satellite' if '/de/' in target else 'managed'
            selected[target] = dict(paths=[control_reference if ref else owner], group=role, sha256=wpf.digest(dest))
        contract = wpf.pack_contract(selected, {'f' * 64: 'Probe-cycle'})
        contract['cultures'] = ['de']

        def compose(name, expected=None):
            work = root / name
            work.mkdir()
            (work / 'contract.json').write_text(json.dumps(contract))
            result = subprocess.run([dotnet, tool / 'bin/Release/net11.0/WpfPacks.dll', root, root,
                                     'ref', 'runtime', 'contract.json', 'receipt.json'], cwd=work,
                                    capture_output=True, text=True, timeout=60)
            if expected:
                self.assertNotEqual(0, result.returncode)
                self.assertIn(expected, result.stdout + result.stderr)
            else:
                self.assertEqual(0, result.returncode, result.stdout + result.stderr)
            return work / 'ref', work / 'runtime', work / 'receipt.json'

        outputs = compose('positive')
        self.assertEqual(3, wpf.verify_packs(selected, {}, root, *outputs)['verified'])
        receipt = json.loads(outputs[2].read_text())
        self.assertEqual([files['Probe.dll']], receipt['ref/net11.0/Probe.dll']['paths'])
        reference = root / 'artifacts/bin' / files['Probe.dll']
        other = root / 'artifacts/bin' / control_reference
        other.parent.mkdir(parents=True)
        reference.rename(other)
        compose('wrong-platform', 'Probe.dll')
        other.rename(reference)
        extra = outputs[1] / 'unexpected.txt'
        extra.write_text('extra')
        with self.assertRaisesRegex(ValueError, 'inventory'):
            wpf.verify_packs(selected, {}, root, *outputs)
        extra.unlink()
        outputs[2].write_text('{}')
        with self.assertRaisesRegex(ValueError, 'receipt'):
            wpf.verify_packs(selected, {}, root, *outputs)
        runtime_xml = outputs[1] / 'data/RuntimeList.xml'
        runtime_xml.write_text(runtime_xml.read_text(encoding='utf-8').replace('Culture="de"', 'Culture="fr"'),
                               encoding='utf-8')
        with self.assertRaisesRegex(ValueError, 'file role'):
            wpf.verify_packs(selected, {}, root, *outputs)
        impl = root / 'artifacts/bin' / files['lib/net11.0/Probe.dll']
        contract['native']['wrong.dll'] = [files['lib/net11.0/Probe.dll'], files['Probe.dll']]
        compose('conflicting-native', 'Conflicting copies')
        contract['native']['wrong.dll'] = [files['lib/net11.0/Probe.dll']]
        compose('wrong-native', 'Expected a Windows x64 native DLL')
        contract['native'].clear()
        shutil.copyfile(impl, root / 'artifacts/bin' / files['Probe.dll'])
        compose('implementation', 'Unexpected WPF assembly role')
        cycle = root / 'artifacts/bin/Probe-cycle'
        cycle.mkdir()
        shutil.copyfile(impl, cycle / 'Probe.dll')
        compose('cycle', 'Cycle breaker')
