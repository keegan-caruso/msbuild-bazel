"""Check evidence from the Windows-only WPF consumer with portable controls."""
import copy
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET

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
                      [lines[0].replace('A' * 64, 'B' * 64)] + lines[1:], lines + ['malformed-line']]:
            with self.assertRaisesRegex(ValueError, 'compiler reference'):
                probe.verify_references(wrong, self.manifest)
        probe.verify_references([lines[0].replace('WindowsBase.dll', 'windowsbase.dll')] + lines[1:], self.manifest)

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
                            ('runtime', 'directwriteforwarder.dll'),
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

    def test_prepare_standalone_and_combined_consumer_and_verify_build(self):
        fake_root = self.root / 'repo'
        packs = fake_root / 'tests/desktop/packs'
        packs.mkdir(parents=True)
        shutil.copyfile(probe.ROOT / 'tests/desktop/packs/wpf.json', packs / 'wpf.json')
        fixture = fake_root / 'tests/fixtures/windows-desktop'
        (fixture / 'Logic').mkdir(parents=True)
        (fixture / 'WpfApp').mkdir(parents=True)
        (fixture / 'Logic/Logic.csproj').write_text('<Project Sdk="Microsoft.NET.Sdk" />', encoding='utf-8')
        (fixture / 'Logic/Message.cs').write_text('public static class Message {}', encoding='utf-8')
        (fixture / 'WpfApp/MainWindow.xaml').write_text('<Window><StackPanel></StackPanel></Window>', encoding='utf-8')
        (fixture / 'WpfApp/MainWindow.xaml.cs').write_text('public partial class MainWindow {}', encoding='utf-8')
        (fixture / 'WpfApp/WpfApp.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0-windows</TargetFramework></PropertyGroup><ItemGroup /></Project>',
            encoding='utf-8')
        (fixture / 'mapping.json').write_text(json.dumps({'projects': {'WpfApp/WpfApp.csproj': {}}}), encoding='utf-8')

        producer = self.root / 'wpf-producer'
        producer.mkdir()
        packages = [dict(id=name, version=probe.SUPPORT_VERSION) for name in (*probe.SUPPORT, 'Microsoft.Private.Winforms')]
        (producer / 'nuget.lock.json').write_text(json.dumps(dict(packages=packages)), encoding='utf-8')
        forms = self.root / 'forms-producer'
        forms.mkdir()
        (forms / 'BUILD.bazel').write_text('# forms\n', encoding='utf-8')

        with patch.object(probe, 'ROOT', fake_root):
            standalone = self.root / 'standalone'
            probe.prepare(producer, standalone)
            proj = ET.parse(standalone / 'WpfApp/WpfApp.csproj')
            pkgs = {el.attrib['Include'] for el in proj.iter('PackageReference')}
            self.assertIn('Microsoft.Private.Winforms', pkgs)
            self.assertIn('System.Windows.Extensions', pkgs)
            self.assertIn('Swatch', (standalone / 'WpfApp/MainWindow.xaml').read_text(encoding='utf-8'))
            self.assertFalse((standalone / 'WpfApp/Forms.cs').exists())

            combined = self.root / 'combined'
            probe.prepare(producer, combined, forms=forms)
            cproj = ET.parse(combined / 'WpfApp/WpfApp.csproj')
            ext = [el for el in cproj.iter('PackageReference') if el.attrib['Include'] == 'System.Windows.Extensions']
            self.assertEqual(1, len(ext))
            self.assertEqual('all', ext[0].attrib.get('ExcludeAssets'))
            self.assertTrue((combined / 'WpfApp/Forms.cs').is_file())
            self.assertIn('SelectSourceReferences', (combined / 'WpfApp/Directory.Build.targets').read_text(encoding='utf-8'))

        # Exercise verify_build against a synthetic bazel-bin layout.
        out = self.root / 'bazel-bin'
        products = out / 'graph.graph/workspace/WpfApp/bin/Release/net11.0-windows'
        baml = out / 'graph.graph/intermediates/WpfApp/obj/Release/net11.0-windows/MainWindow.baml'
        baml.parent.mkdir(parents=True)
        baml.write_bytes(b'baml')
        products.mkdir(parents=True)
        contract = json.loads((packs / 'wpf.json').read_text(encoding='utf-8'))
        manifest = {}
        ref_lines = []
        target_libs = {}
        libraries = {}
        for name in contract['references']:
            dll = ('Fluent' if name == 'PresentationFramework.Fluent' else name) + '.dll'
            sha = hashlib.sha256(('ref:' + dll).encode()).hexdigest()
            manifest[probe.REF + dll] = dict(sha256=sha)
            if name in probe.REFERENCES:
                ref_lines.append(f'C:/w/WpfApp/assets/ref/{probe.REF}{dll}|{sha}')
        for name in contract['managed']:
            file = products / (name + '.dll')
            file.write_bytes(('impl:' + name).encode())
            manifest[probe.LIB + name + '.dll'] = dict(sha256=probe.digest(file))
            target_libs[name + '/1.0'] = {'runtime': {name + '.dll': {}}}
            libraries[name + '/1.0'] = {'type': 'reference'}
            if name in contract['satellites']:
                for culture in contract['cultures']:
                    sat = products / culture / (name + '.resources.dll')
                    sat.parent.mkdir(parents=True, exist_ok=True)
                    sat.write_bytes((culture + name).encode())
                    manifest[f'{probe.LIB}{culture}/{name}.resources.dll'] = dict(sha256=probe.digest(sat))
        for name in contract['native']:
            file = products / name
            file.write_bytes(('native:' + name).encode())
            manifest[probe.NATIVE + name] = dict(sha256=probe.digest(file))
        source_manifest = out / 'external/wpf_graph+/wpf_packs.manifest.json'
        source_manifest.parent.mkdir(parents=True)
        raw_manifest = json.dumps(manifest)
        source_manifest.write_text(raw_manifest, encoding='utf-8')
        (products / 'wpf.selection.json').write_text(raw_manifest, encoding='utf-8')
        (products / 'source.references.txt').write_text('\n'.join(ref_lines) + '\n', encoding='utf-8')
        (products / 'WpfApp.deps.json').write_text(json.dumps(dict(
            runtimeTarget={'name': 'app'}, targets={'app': target_libs}, libraries=libraries)), encoding='utf-8')
        (products / 'WpfApp.runtimeconfig.json').write_text(json.dumps(dict(
            runtimeOptions={'framework': {'name': 'Microsoft.NETCore.App'}})), encoding='utf-8')
        verified_products, verified_manifest = probe.verify_build(out)
        self.assertEqual(products, verified_products)
        self.assertEqual(manifest, verified_manifest)

    def test_run_matrix_passes_flags_to_bazel_info_and_checks_all_hits(self):
        app = dict(mnemonic='MSBuildGraph', targetLabel='//:graph')
        pack = dict(mnemonic='WpfPacks', targetLabel='@@wpf_graph+//:wpf_packs')
        base = dict(app='app', baml='baml', logic='logic', wpf='wpf')
        # Revert/recovery must fail if a non-graph action misses cache.
        with self.assertRaisesRegex(ValueError, 'hit cache'):
            edits.check_phase('xaml-revert', edits.summarize([dict(app, cacheHit=True), pack]), base, base)

        work = self.root / 'matrix'
        work.mkdir()
        app_dir = work / 'app'
        app_dir.mkdir()
        flags = ['--action_env=RULES_MSBUILD_GRAPH_SINGLE_NODE=1']
        seen_cmds = []

        shutdowns = 0

        def fake_run(cmd, **kwargs):
            nonlocal shutdowns
            seen_cmds.append(cmd)
            if 'info' in cmd and 'bazel-bin' in cmd:
                return subprocess.CompletedProcess(cmd, 0, stdout=str(work / 'bin').encode() + b'\n', stderr=b'WARNING: trailing\n')
            if 'build' in cmd:
                for arg in cmd:
                    if arg.startswith('--execution_log_json_file='):
                        trace = Path(arg.split('=', 1)[1])
                        phase = trace.name.removesuffix('.execution.json')
                        rec = [] if phase == 'warm' else [dict(app, cacheHit=phase == 'recovery')]
                        trace.write_text('\n'.join(json.dumps(r) for r in rec), encoding='utf-8')
            if 'shutdown' in cmd:
                shutdowns += 1
                if shutdowns > 1:
                    return subprocess.CompletedProcess(cmd, 1, stdout=b'shutdown failed', stderr=b'')
            return subprocess.CompletedProcess(cmd, 0, stdout=b'ok', stderr=b'')

        # Pre-create work/fresh to verify base isn't clobbered before the check and original error isn't masked.
        (work / 'fresh').mkdir()
        with patch.object(edits, 'bazel_startup', side_effect=lambda *a: ['bazel', *a]), \
                patch.object(edits, 'bazel_environment', return_value={}), \
                patch.object(edits.subprocess, 'run', side_effect=fake_run):
            with self.assertRaisesRegex(ValueError, 'fresh output base'):
                edits.run_matrix(
                    work=work, app=app_dir, base=work / 'o', targets=['//:graph'], flags=flags, edits=[],
                    inspect_build=lambda _: ({}, dict(base)), inspect_launch=lambda *_: 'ok',
                    producer_check=lambda _: None)
        info_cmds = [cmd for cmd in seen_cmds if 'info' in cmd and 'bazel-bin' in cmd]
        self.assertTrue(info_cmds)
        for cmd in info_cmds:
            self.assertIn(flags[0], cmd)
        final_shutdown = [cmd for cmd in seen_cmds if 'shutdown' in cmd][-1]
        self.assertIn('--output_base=' + str(work / 'o'), final_shutdown)

    def test_wpf_edits_requires_dotnet_root(self):
        with patch.dict(os.environ, {'DOTNET_ROOT': ''}):
            with self.assertRaisesRegex(ValueError, 'DOTNET_ROOT'):
                wpf_edits.check_producer(self.root / 'w', self.root, 'first')


class WpfGuardTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        sdk = os.environ.get('RULES_MSBUILD_DOTNET_ROOT')
        if not sdk:
            raise unittest.SkipTest('Set RULES_MSBUILD_DOTNET_ROOT to run portable WPF guard controls')
        cls.temporary = tempfile.TemporaryDirectory(prefix='wpf-guard-')
        cls.addClassCleanup(cls.temporary.cleanup)
        cls.root = Path(cls.temporary.name)
        cls.dotnet = Path(sdk) / ('dotnet.exe' if os.name == 'nt' else 'dotnet')
        (cls.root / 'WpfGuard.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework>'
            '<OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>'
            '<UseAppHost>false</UseAppHost></PropertyGroup></Project>', encoding='utf-8')
        (cls.root / 'NuGet.Config').write_text('<configuration><packageSources><clear /></packageSources></configuration>', encoding='utf-8')
        (cls.root / 'Program.cs').write_text((probe.ROOT / 'tests/graph_build/WpfConsumer.cs.txt').read_text(encoding='utf-8'), encoding='utf-8')
        (cls.root / 'Stubs.cs').write_text("""
namespace System.Windows {
    public record struct Vector;
    public struct Int32Rect { public Int32Rect(int x, int y, int w, int h) {} }
    public class RoutedEventArgs { public RoutedEventArgs(object e) {} }
    public class Application { public void Shutdown() {} }
    public class Window {
        public Controls.Button Counter { get; } = new();
        public Controls.TextBlock Result { get; } = new();
        public object Swatch { get; } = new();
        public void Show() {}
        public void UpdateLayout() {}
        public void Close() {}
    }
}
namespace System.Windows.Controls {
    public class Button {
        public static object ClickEvent { get; } = new();
        public object Content { get; } = "compiled-xaml-v1";
        public void RaiseEvent(RoutedEventArgs e) {}
    }
    public class TextBlock { public string Text { get; } = "desktop-v1:2"; }
}
namespace System.Windows.Interop { public enum RenderMode { SoftwareOnly } }
namespace System.Windows.Media {
    public static class RenderOptions { public static Interop.RenderMode ProcessRenderMode { get; set; } }
    public static class PixelFormats { public static object Pbgra32 { get; } = new(); }
    public static class VisualTreeHelper { public static Vector GetOffset(object v) => default; }
}
namespace System.Windows.Media.Imaging {
    public class RenderTargetBitmap {
        public RenderTargetBitmap(int w, int h, double dx, double dy, object fmt) {}
        public void Render(object v) {}
        public void CopyPixels(Int32Rect r, byte[] p, int s, int o) {}
    }
}
namespace DesktopWpf { internal class MainWindow : System.Windows.Window {} }
""", encoding='utf-8')
        result = subprocess.run([str(cls.dotnet), 'build', 'WpfGuard.csproj', '-c', 'Release', '-v:q'],
                                cwd=cls.root, capture_output=True, text=True, timeout=120)
        if result.returncode:
            raise AssertionError(result.stdout + result.stderr)
        cls.output = cls.root / 'bin/Release/net11.0'

    def invoke(self, manifest):
        (self.output / 'wpf.selection.json').write_text(json.dumps(manifest), encoding='utf-8')
        return subprocess.run([str(self.dotnet), str(self.output / 'WpfGuard.dll')],
                              cwd=self.output, capture_output=True, text=True, timeout=30)

    def test_wpf_guard_rejects_missing_tampered_and_invalid_prefix(self):
        dll = self.output / 'PresentationFramework.dll'
        dll.unlink(missing_ok=True)
        res = self.invoke({'runtimes/win-x64/lib/net11.0/PresentationFramework.dll': {'sha256': '0' * 64}})
        self.assertNotEqual(0, res.returncode)
        self.assertIn('Missing WPF product: PresentationFramework.dll', res.stderr)
        self.assertNotIn('WPF-RECEIPT:', res.stdout)

        dll.write_bytes(b'tampered')
        try:
            res = self.invoke({'runtimes/win-x64/lib/net11.0/PresentationFramework.dll': {'sha256': '0' * 64}})
            self.assertNotEqual(0, res.returncode)
            self.assertIn('Unexpected WPF product: PresentationFramework.dll', res.stderr)
        finally:
            dll.unlink(missing_ok=True)

        res = self.invoke({'runtimes/win-x64/other/PresentationFramework.dll': {'sha256': '0' * 64}})
        self.assertNotEqual(0, res.returncode)
        self.assertIn('Unexpected WPF pack entry:', res.stderr)
