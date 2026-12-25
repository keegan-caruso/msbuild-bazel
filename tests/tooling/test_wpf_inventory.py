"""WPF inventory controls use owner paths, including the independent reference projects."""
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
import unittest
import xml.etree.ElementTree as ET

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'graph_build'))
import wpf_inventory as wpf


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
